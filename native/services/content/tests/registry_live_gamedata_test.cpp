// SPDX-License-Identifier: MIT
// kiln.content, host test (dev.32): the registry's live back-end over kiln.gamedata's entries, the buffs and abilities
// registries, on the one gamedata-section writer (registry_live.cpp bind_section, bind_section_scalar, bind_event_time) through
// its gd_* seams (content.h), on the real store, IR and composition and the repository's regmap rows (every build row ok:
// regmap_fixture.sh). registry_live_test.cpp's GdSectionFake stands in for gamedata_packs.cpp: a made-up buff record and an
// ability's events in the test arena.
//   - buffs.duration (a time) and buffs.stacking (an enum): write, read back, revert; a relative edit; a pack below the registry;
//     another writer after Kiln's layer (compare-before-write keeps its bytes); read-only fields refused;
//   - abilities.timing.release: the first spawn and every spawn at the same moment move together, a later spawn stays; a
//     relative edit; revert; kiln.gamedata is told after each flush (gd_section_written);
//   - an ability without the moment refuses that entry alone at an entry point, the whole change in a Manual transaction;
//   - without kiln.gamedata's entries in this world the registries refuse, named;
//   - dev.32 round 2: buffs.magnitude (the buff's one whole or fractional config, as perks.value), buffs.tick.interval (the time
//     config by the buff's Impact program, regmap "programs"), abilities.length (the first part's length);
//   - reg-abilities 2a: individual release times, impulse durations and pushes: read/write/revert, relative add, another mod's
//     live write of the same slot, and length changes refused;
//   - reg-abilities 2b: per-event flags and configs (absent reads null, targeted absence and not_exact refuse), and individual
//     list time edits taken out of the first timing moment (the first remaining event anchors it);
//   - review-abil: a whole element or list that leaves an event's absent config out is written (one that sets it is refused);
//     list rows the list binder refuses whole take no event out of a timing moment (another mod's moment stays applied); a moment
//     whose every event a list edit sets waits (no refusal, nothing written, reads null with the reason) and applies again once
//     the claim ends.
#define main registry_live_baseline_main
#include "registry_live_test.cpp"
#undef main
#include "services/kiln_registry_live.h"

namespace {
constexpr uint32_t BUFF = 0xcdbe9c80u, CAST = 0xabc0001u, TURN = 0xabc0002u, BURN = 0x748645cdu;
constexpr size_t BUFF_AT = 0x50000, CAST_AT = 0x51000, TURN_AT = 0x52000, BURN_AT = 0x53000;
// dev.32 round 2: a burn's record (its program the burn's, mapped in regmap/common/buffs.json "programs"): its fire damage per
// tick, a Sint32 config (its magnitude), and the time it waits before each tick (its tick interval); the rested buff's program
// is one Kiln does not map, and it holds no amount
constexpr size_t BURN_PROG = BURN_AT + 0x4c, BURN_DAMAGE = BURN_AT + 0x80, BURN_WAIT = BURN_AT + 0x90, BUFF_PROG = BUFF_AT + 0x4c;
// dev.32 R2d: two more of the burn's configs for its raw map (buffs.configs): a Sint32 no named field names, an enum config, and a
// buff reference (read, never written)
constexpr size_t BURN_EXTRA = BURN_AT + 0xa0, BURN_PUSH = BURN_AT + 0xa8, BURN_REF = BURN_AT + 0xb0;
// review of R2d: a second time config the burn carries, 0xe21b4b72 (the wait of the shock-like programs), 0.2 s; and the program of one
// of those (11dc1506-843b-4034-8d54-6a17dfc9682a, mapped to 0xe21b4b72), as a data pack may switch the burn to it
constexpr size_t BURN_SHOCK_WAIT = BURN_AT + 0xc0;
const uint8_t SHOCK_PROGRAM[16] = {0x11, 0xdc, 0x15, 0x06, 0x84, 0x3b, 0x40, 0x34, 0x8d, 0x54, 0x6a, 0x17, 0xdf, 0xc9, 0x68, 0x2a};
constexpr size_t CAST_LENGTH = CAST_AT + 0x100;
constexpr size_t IMPULSE0 = CAST_AT + 0x200, IMPULSE1 = CAST_AT + 0x240;
// reg-abilities 2b: a second payment, their masks, one own mana cost, and two buff events (only the first has an own duration).
constexpr size_t PAY1 = CAST_AT + 0x300, COST_MASK0 = CAST_AT + 0x310, COST_MASK1 = CAST_AT + 0x311, COST_MANA = CAST_AT + 0x318;
constexpr size_t BUFF_EVENT0 = CAST_AT + 0x340, BUFF_EVENT1 = CAST_AT + 0x360, BUFF_EVENT_DURATION = CAST_AT + 0x380;
// 51a10f44-8a11-46e4-90a1-ff5abd0b8b9b as registry_live_test.cpp's guid_text prints it (the bytes in memory order; kiln.content's
// game.cpp prints the game's keen::Guid layout, u32 u16 u16 little-endian, which tools/kfc's decode and regmap/common use)
const uint8_t BURN_PROGRAM[16] = {0x51, 0xa1, 0x0f, 0x44, 0x8a, 0x11, 0x46, 0xe4, 0x90, 0xa1, 0xff, 0x5a, 0xbd, 0x0b, 0x8b, 0x9b};
constexpr uint32_t GD_BUFFS = 16 + 4, GD_SEQUENCES = 16 + 3;
const uint8_t G5[16] = {5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5}, G6[16] = {6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6};
// the cast's events (each a keen::Time at its address): the first spawn at 0.65 s with a payment at the same moment (another kind),
// a second spawn at 0.65 s (moves with the first), a third at 0.9 s (stays)
constexpr size_t SPAWN0 = CAST_AT + 0x00, PAY0 = CAST_AT + 0x20, SPAWN1 = CAST_AT + 0x40, SPAWN2 = CAST_AT + 0x60, TURN_SPAWN = TURN_AT;
// dev.32 J1b: the cast's first sound, visual effect, camera shake and noise (SpellTweaks' sequences edits)
constexpr size_t SFX0 = CAST_AT + 0x80, VFX0 = CAST_AT + 0xa0, SHAKE0 = CAST_AT + 0xc0, NOISE0 = CAST_AT + 0xe0;
// attr-gear R4: each release's chance (float), counts (two bytes), consume (bool) and skill references (16 bytes each), release i at
// RELEASE_AT + i * 0x40: chance +0, min +4, max +5, consume +6, skill +0x10, forbiddenSkill +0x20. Release 1 needs the skill node
// SKILL_NODE (registry_live_test.cpp's made-up tree) through 16 bytes of the game's own (any 16 bytes whose FNV-1a is the node's id).
constexpr size_t RELEASE_AT = CAST_AT + 0x400;
constexpr size_t rel_at(size_t i, size_t member) { return RELEASE_AT + i * 0x40 + member; }
constexpr size_t R_CHANCE = 0, R_MIN = 4, R_MAX = 5, R_CONSUME = 6, R_SKILL = 0x10, R_FORBIDDEN = 0x20;
const uint8_t GAME_SKILL_REF[16] = {0x67, 0x61, 0x6d, 0x65, 0x2e, 0x6d, 0x75, 0x6c, 0x74, 0x69, 0x2e, 0x00, 0xee, 0xfb, 0xc8, 0x00};  // FNV-1a 0x4475e8dd
// a node whose GUID the id table holds (as a node a mod adds): G7's sixteen 7s
const uint8_t G7[16] = {7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7};
int& g_written = g_gd_written;  // gd_section_written calls (registry_live_test.cpp's fake)
bool g_hooks = true;            // kiln.gamedata has the buff and the abilities in this world
bool g_no_replace_at_end = false;  // a game build whose buffs have no ReplaceAtEnd

std::shared_ptr<EnumInfo> apply_types() {
    auto en = std::make_shared<EnumInfo>();
    en->values = {{"Invalid", 0}, {"ResetTime", 1}, {"ReplaceAtEnd", 2}, {"Replace", 3}};
    if (g_no_replace_at_end) std::erase_if(en->values, [](const auto& v) { return v.first == "ReplaceAtEnd"; });
    return en;
}
std::shared_ptr<EnumInfo> slot_types() {
    auto en = std::make_shared<EnumInfo>();
    en->values = {{"Food", 0}, {"Buff", 1}, {"Debuff", 2}, {"Rested", 3}, {"TerrainDebuff", 4}};
    return en;
}
Field time_field() {
    Field f;
    f.bytes = 8, f.vt = KILN_CV_TIME, f.is_signed = true, f.writable = true, f.type_name = "keen::Time";
    return f;
}
GdValueSlot slot(uintptr_t addr, Field f, uint32_t kind, uint32_t id, int32_t field) {
    GdValueSlot s;
    s.addr = addr, s.f = std::move(f), s.kind = kind, s.id = id, s.field = field;
    return s;
}

void gd_sections();
void gd_world() {
    world();
    g_written = 0;
    gd_sections();
    mem<uint8_t>(BUFF_AT + 4, 3), mem<uint8_t>(BUFF_AT + 5, 1), mem<int64_t>(BUFF_AT + 8, 10'000'000'000ll), mem<uint8_t>(BUFF_AT + 0x4a, 1);
    for (size_t at : {SPAWN0, PAY0, SPAWN1}) mem<int64_t>(at, 650'000'000ll);
    mem<int64_t>(SPAWN2, 900'000'000ll);
    for (size_t at : {SFX0, SHAKE0, NOISE0}) mem<int64_t>(at, 650'000'000ll);
    mem<int64_t>(VFX0, 630'000'000ll);
    mem<int64_t>(TURN_SPAWN, 200'000'000ll);
    for (int i = 0; i < 16; ++i) mem<uint8_t>(BURN_PROG + i, BURN_PROGRAM[i]), mem<uint8_t>(BUFF_PROG + i, G5[i]);
    mem<int32_t>(BURN_DAMAGE, 3), mem<int64_t>(BURN_WAIT, 900'000'000ll), mem<int64_t>(CAST_LENGTH, 2'083'000'000ll);
    for (size_t i = 0; i < 2; ++i) {
        const size_t at = i ? IMPULSE1 : IMPULSE0;
        mem<int64_t>(at, 300'000'000ll), mem<int64_t>(at + 8, i ? 400'000'000ll : 200'000'000ll);
        for (size_t k = 0; k < 6; ++k) mem<float>(at + 16 + k * 4, static_cast<float>(k + 1 + i * 3));
    }
    mem<int64_t>(PAY1, 700'000'000ll), mem<uint8_t>(COST_MASK0, 0x85), mem<uint8_t>(COST_MASK1, 0x42), mem<int32_t>(COST_MANA, 100);
    mem<int64_t>(BUFF_EVENT0, 400'000'000ll), mem<int64_t>(BUFF_EVENT1, 600'000'000ll), mem<int64_t>(BUFF_EVENT_DURATION, 5'000'000'000ll);
    mem<int32_t>(BURN_EXTRA, 7), mem<uint8_t>(BURN_PUSH, 1), mem<int64_t>(BURN_SHOCK_WAIT, 200'000'000ll);
    // attr-gear R4: release 0 always, one, takes its ammunition; release 1 half the time, one or two, free, needs SKILL_NODE;
    // release 2 a quarter of the time, none or one, takes its ammunition
    const float chances[3] = {1.0f, 0.5f, 0.25f};
    const uint8_t mins[3] = {1, 1, 0}, maxs[3] = {1, 2, 1}, consumes[3] = {1, 0, 1};
    for (size_t i = 0; i < 3; ++i) {
        mem<float>(rel_at(i, R_CHANCE), chances[i]), mem<uint8_t>(rel_at(i, R_MIN), mins[i]), mem<uint8_t>(rel_at(i, R_MAX), maxs[i]);
        mem<uint8_t>(rel_at(i, R_CONSUME), consumes[i]);
        for (int k = 0; k < 16; ++k) mem<uint8_t>(rel_at(i, R_SKILL) + k, i == 1 ? GAME_SKILL_REF[k] : 0), mem<uint8_t>(rel_at(i, R_FORBIDDEN) + k, 0);
    }
}

// kiln.gamedata's buffs and sequences sections in this world, as gamedata_packs.cpp gives them to the one writer (the
// gamedata-section fake of registry_live_test.cpp): the buff by its 32-bit id, the abilities by their GUID, the cast's moments
void gd_sections() {
    GdSectionFake& B = g_gd_sections[KILN_GD_BUFFS];
    GdSectionFake& S = g_gd_sections[KILN_GD_SEQUENCES];
    B = GdSectionFake{}, S = GdSectionFake{};
    if (!g_hooks) return;  // no such entries in this world
    Entry buff;
    buff.id = BUFF, buff.addr = A(BUFF_AT), buff.name = "buff_cdbe9c80";
    B.entries["buff:cdbe9c80"] = buff;
    B.slots[{BUFF, "defaultLifeTime"}] = slot(A(BUFF_AT + 8), time_field(), GD_BUFFS, BUFF, 1);
    Field apply;
    apply.bytes = 1, apply.vt = KILN_CV_INT, apply.enum_kind = KILN_CONTENT_ENUM, apply.en = apply_types(), apply.writable = true;
    B.slots[{BUFF, "applyType"}] = slot(A(BUFF_AT + 5), apply, GD_BUFFS, BUFF, 2);
    Field kind;
    kind.bytes = 1, kind.vt = KILN_CV_INT, kind.enum_kind = KILN_CONTENT_ENUM, kind.en = slot_types(), kind.writable = true;
    B.slots[{BUFF, "slot"}] = slot(A(BUFF_AT + 4), kind, GD_BUFFS, BUFF, 3);
    Field prog;
    prog.bytes = 16, prog.vt = KILN_CV_GUID, prog.ref = true, prog.writable = true, prog.type_name = "keen::ImpactProgramReference";
    B.slots[{BUFF, "impact"}] = slot(A(BUFF_PROG), prog, GD_BUFFS, BUFF, 4);
    B.shown[BUFF] = "none";  // the rested buff holds no amount
    Entry burn;
    burn.id = BURN, burn.addr = A(BURN_AT), burn.name = "buff_748645cd";
    B.entries["buff:748645cd"] = burn;
    B.slots[{BURN, "impact"}] = slot(A(BURN_PROG), prog, GD_BUFFS, BURN, 4);
    Field dmg;
    dmg.bytes = 4, dmg.vt = KILN_CV_INT, dmg.is_signed = true, dmg.writable = true, dmg.type_name = "keen::sint32";
    B.slots[{BURN, "impactValues.0xfe2ff8bc"}] = slot(A(BURN_DAMAGE), dmg, GD_BUFFS, BURN, 5);
    B.shown[BURN] = "impactValues.0xfe2ff8bc";
    B.slots[{BURN, "impactValues.0x765574f2"}] = slot(A(BURN_WAIT), time_field(), GD_BUFFS, BURN, 6);
    B.slots[{BURN, "impactValues.0x33333333"}] = slot(A(BURN_EXTRA), dmg, GD_BUFFS, BURN, 8);
    Field push;
    push.bytes = 1, push.vt = KILN_CV_INT, push.enum_kind = KILN_CONTENT_ENUM, push.writable = true;
    push.en = std::make_shared<EnumInfo>(), push.en->values = {{"None", 0}, {"Small", 1}, {"Big", 2}};
    B.slots[{BURN, "impactValues.0xe5254945"}] = slot(A(BURN_PUSH), push, GD_BUFFS, BURN, 9);
    B.slots[{BURN, "impactValues.0x5adb2644"}] = slot(A(BURN_REF), prog, GD_BUFFS, BURN, 10);
    B.slots[{BURN, "impactValues.0xe21b4b72"}] = slot(A(BURN_SHOCK_WAIT), time_field(), GD_BUFFS, BURN, 11);
    Entry cast, turn;
    cast.id = CAST, cast.addr = A(CAST_AT), cast.name = "Fire_Cast";
    turn.id = TURN, turn.addr = A(TURN_AT), turn.name = "Turn";
    S.entries[guid_text(G5)] = cast, S.entries[guid_text(G6)] = turn;
    S.slots[{CAST, "subSequences[0].length"}] = slot(A(CAST_LENGTH), time_field(), GD_SEQUENCES, CAST, 11);  // its own field index (J1b's events take 7-10)
    S.events[{CAST, "keen::actor::SpawnEntityEvent"}] = {slot(A(SPAWN0), time_field(), GD_SEQUENCES, CAST, 4),
                                                         slot(A(SPAWN1), time_field(), GD_SEQUENCES, CAST, 5)};
    S.events[{TURN, "keen::actor::SpawnEntityEvent"}] = {slot(A(TURN_SPAWN), time_field(), GD_SEQUENCES, TURN, 4)};
    S.events[{CAST, "keen::actor::PayUsageCost"}] = {slot(A(PAY0), time_field(), GD_SEQUENCES, CAST, 6)};
    S.events[{CAST, "keen::SfxNotifierEvent"}] = {slot(A(SFX0), time_field(), GD_SEQUENCES, CAST, 7)};
    S.events[{CAST, "keen::VfxNotifierEvent"}] = {slot(A(VFX0), time_field(), GD_SEQUENCES, CAST, 8)};
    S.events[{CAST, "keen::actor::CameraShakeEvent"}] = {slot(A(SHAKE0), time_field(), GD_SEQUENCES, CAST, 9)};
    S.events[{CAST, "keen::actor::TriggerNoiseEvent"}] = {slot(A(NOISE0), time_field(), GD_SEQUENCES, CAST, 10)};
    // gd_event_slots above holds only the first moment; gd_variant_slots sees every event in the game's order.
    const std::string releases = "subSequences[0].events[keen::actor::SpawnEntityEvent";
    S.lists[{CAST, releases + "#*]"}] = 3;
    for (size_t i = 0; i < 3; ++i)
        S.slots[{CAST, releases + "#" + std::to_string(i) + "].time"}] = slot(A(i == 0 ? SPAWN0 : i == 1 ? SPAWN1 : SPAWN2), time_field(), GD_SEQUENCES, CAST, 20 + i);
    // attr-gear R4: the release members as kiln.gamedata's leaves give them (gamedata_walk.cpp leaf_of): a float32, two uint8, a
    // bool, two 16-byte references (keen::skilltree_nodes::NodeReference)
    Field chance_f, count_f, consume_f, node_f;
    chance_f.bytes = 4, chance_f.vt = KILN_CV_FLOAT, chance_f.writable = true, chance_f.type_name = "keen::float32";
    count_f.bytes = 1, count_f.vt = KILN_CV_INT, count_f.writable = true, count_f.type_name = "keen::uint8";
    consume_f.bytes = 1, consume_f.vt = KILN_CV_BOOL, consume_f.writable = true, consume_f.type_name = "keen::bool";
    node_f.bytes = 16, node_f.vt = KILN_CV_GUID, node_f.ref = true, node_f.writable = true, node_f.type_name = "keen::skilltree_nodes::NodeReference";
    for (size_t i = 0; i < 3; ++i) {
        const std::string prefix = releases + "#" + std::to_string(i) + "].";
        const int32_t field = 100 + static_cast<int32_t>(i) * 8;
        S.slots[{CAST, prefix + "chance"}] = slot(A(rel_at(i, R_CHANCE)), chance_f, GD_SEQUENCES, CAST, field);
        S.slots[{CAST, prefix + "minSpawnCount"}] = slot(A(rel_at(i, R_MIN)), count_f, GD_SEQUENCES, CAST, field + 1);
        S.slots[{CAST, prefix + "maxSpawnCount"}] = slot(A(rel_at(i, R_MAX)), count_f, GD_SEQUENCES, CAST, field + 2);
        S.slots[{CAST, prefix + "consume"}] = slot(A(rel_at(i, R_CONSUME)), consume_f, GD_SEQUENCES, CAST, field + 3);
        S.slots[{CAST, prefix + "requiredSkill"}] = slot(A(rel_at(i, R_SKILL)), node_f, GD_SEQUENCES, CAST, field + 4);
        S.slots[{CAST, prefix + "forbiddenSkill"}] = slot(A(rel_at(i, R_FORBIDDEN)), node_f, GD_SEQUENCES, CAST, field + 5);
    }
    const std::string impulses = "subSequences[0].events[keen::actor::ImpulseEvent";
    S.lists[{CAST, impulses + "#*]"}] = 2;
    Field push_value;
    push_value.bytes = 4, push_value.vt = KILN_CV_FLOAT, push_value.writable = true;
    for (size_t i = 0; i < 2; ++i) {
        const size_t at = i ? IMPULSE1 : IMPULSE0;
        const std::string prefix = impulses + "#" + std::to_string(i) + "].";
        S.slots[{CAST, prefix + "time"}] = slot(A(at), time_field(), GD_SEQUENCES, CAST, 30 + i * 8);
        S.slots[{CAST, prefix + "duration"}] = slot(A(at + 8), time_field(), GD_SEQUENCES, CAST, 31 + i * 8);
        size_t k = 0;
        for (const char* vector : {"orientedImpulse", "uprightImpulse"})
            for (const char* axis : {"x", "y", "z"}) {
                S.slots[{CAST, prefix + vector + "." + axis}] = slot(A(at + 16 + k * 4), push_value, GD_SEQUENCES, CAST, 32 + i * 8 + k);
                ++k;
            }
    }
    const std::string costs = "subSequences[0].events[keen::actor::PayUsageCost";
    S.lists[{CAST, costs + "#*]"}] = 2;
    Field mask;
    mask.bytes = 1, mask.vt = KILN_CV_INT, mask.writable = true, mask.enum_kind = KILN_CONTENT_FLAGS;
    mask.en = std::make_shared<EnumInfo>();
    mask.en->values = {{"Stamina", 0}, {"Mana", 1}, {"FuelAmount", 2}, {"FuelCharges", 3}, {"SpecialAbility", 4}};
    for (size_t i = 0; i < 2; ++i) {
        const std::string prefix = costs + "#" + std::to_string(i) + "].";
        S.slots[{CAST, prefix + "time"}] = slot(A(i ? PAY1 : PAY0), time_field(), GD_SEQUENCES, CAST, 50 + i * 2);
        S.slots[{CAST, prefix + "ignoreCostMask"}] = slot(A(i ? COST_MASK1 : COST_MASK0), mask, GD_SEQUENCES, CAST, 51 + i * 2);
        for (const char* id : {"0x727d7f78", "0xaf236ece", "0xc8492400", "0xe99aaff8", "0x2de5f1f5"})
            if (i == 0 && std::string(id) == "0xaf236ece") S.slots[{CAST, prefix + "impactValues." + id}] = slot(A(COST_MANA), dmg, GD_SEQUENCES, CAST, 54);
            else S.absent.insert({CAST, prefix + "impactValues." + id});
    }
    const std::string buffs = "subSequences[0].events[keen::actor::ApplyBuffEvent";
    S.lists[{CAST, buffs + "#*]"}] = 2;
    for (size_t i = 0; i < 2; ++i) {
        const std::string prefix = buffs + "#" + std::to_string(i) + "].";
        S.slots[{CAST, prefix + "time"}] = slot(A(i ? BUFF_EVENT1 : BUFF_EVENT0), time_field(), GD_SEQUENCES, CAST, 55 + i);
        if (i == 0) S.slots[{CAST, prefix + "impactValues.0xbee6d4a9"}] = slot(A(BUFF_EVENT_DURATION), time_field(), GD_SEQUENCES, CAST, 57);
        else S.absent.insert({CAST, prefix + "impactValues.0xbee6d4a9"});
    }
    S.events[{CAST, "keen::actor::ApplyBuffEvent"}] = {slot(A(BUFF_EVENT0), time_field(), GD_SEQUENCES, CAST, 55)};
    // attr-gear R4: the world's skill tree as kiln.gamedata lists it (by 32-bit id; no values bound here): the made-up tree's two
    // nodes and one whose GUID is G7
    GdSectionFake& K = g_gd_sections[KILN_GD_SKILLS];
    K = GdSectionFake{};
    for (const uint32_t id : {SKILL_NODE, ROOT_NODE, kc::fnv1a(G7, 16)}) {
        Entry node;
        node.id = id, node.name = "skill_" + std::to_string(id);
        K.entries["node:" + std::to_string(id)] = node;
    }
}

void install_hooks(RegistryLive& in) {
    g_no_replace_at_end = false;
    in.ids["abilities|game:fire_cast"] = guid_text(G5), in.ids["abilities|game:turn"] = guid_text(G6);
    in.nums["buffs|game:buff_cdbe9c80"] = BUFF, in.nums["buffs|game:buff_748645cd"] = BURN;
    // attr-gear R4: the skills registry's ids (a node by its 32-bit id; the G7 node with its GUID, as the id table has a mod's node)
    in.nums["skills|game:skill_4475e8dd"] = SKILL_NODE, in.nums["skills|game:skill_8efcc472"] = ROOT_NODE;
    in.nums["skills|game:skill_g7"] = kc::fnv1a(G7, 16), in.ids["skills|game:skill_g7"] = guid_text(G7);
    in.nums["skills|game:skill_gone"] = 0x0badf00du;  // a node of the id table the world's tree does not have
    for (const char* f : {"buffs.duration", "buffs.stacking", "buffs.kind", "abilities.timing.release", "abilities.timing.cost", "abilities.timing.hit",
                          "abilities.timing.sound", "abilities.timing.effect", "abilities.timing.shake", "abilities.timing.noise",
                          "buffs.magnitude", "buffs.tick.interval", "abilities.length", "abilities.releases", "abilities.impulses", "abilities.costs", "abilities.buffs", "abilities.timing.buff", "buffs.configs"})
        in.decoded.insert(f);
}

registry::BaseModel gd_base() {
    registry::BaseModel b = base();
    registry::BaseModel::Entry buff, cast, turn;
    buff.id = "game:buff_cdbe9c80";
    buff.fields["duration"] = registry::Value::number(10), buff.fields["stacking"] = registry::Value::text("refresh");
    buff.fields["kind"] = registry::Value::text("rested"), buff.fields["saved"] = registry::Value::boolean(true);
    b.registries["buffs"].push_back(buff);
    registry::BaseModel::Entry burn;
    burn.id = "game:buff_748645cd";
    burn.fields["duration"] = registry::Value::number(1), burn.fields["stacking"] = registry::Value::text("refresh");
    burn.fields["magnitude"] = registry::Value::number(3), burn.fields["tick.interval"] = registry::Value::number(0.9);
    // dev.32 R2d: the raw map as the model gives it ({kind, value[, values]} per key) and its keys that are a named field's place
    auto cell = [](const char* kind, registry::Value v, std::vector<std::string> names = {}) {
        registry::Value c;
        c.kind = registry::Value::Struct, c.keys = {"kind", "value"}, c.list = {registry::Value::text(kind), std::move(v)};
        if (!names.empty()) {
            std::vector<registry::Value> vs;
            for (const auto& n : names) vs.push_back(registry::Value::text(n));
            c.keys.push_back("values"), c.list.push_back(registry::Value::of_list(std::move(vs)));
        }
        return c;
    };
    registry::Value configs;
    configs.kind = registry::Value::Struct;
    configs.keys = {"0x33333333", "0x5adb2644", "0x765574f2", "0xe21b4b72", "0xe5254945", "0xfe2ff8bc"};
    configs.list = {cell("sint32", registry::Value::integer(7)), cell("reference", registry::Value::text("11ba3313-8166-481a-933f-000000000001")),
                    cell("time", registry::Value::number(0.9)), cell("time", registry::Value::number(0.2)),
                    cell("enum", registry::Value::text("Small"), {"None", "Small", "Big"}), cell("sint32", registry::Value::integer(3))};
    burn.fields["configs"] = configs;
    burn.covers = {{"configs.0xfe2ff8bc", "magnitude"}, {"configs.0x765574f2", "tick.interval"}};
    b.registries["buffs"].push_back(burn);
    b.registries["buffs"][0].fields["configs"] = registry::Value{};  // the rested buff (first): a map without keys
    b.registries["buffs"][0].fields["configs"].kind = registry::Value::Struct;
    cast.id = "game:fire_cast";
    cast.fields["timing.release"] = registry::Value::number(0.65), cast.fields["timing.cost"] = registry::Value::number(0.65);
    for (const char* f : {"timing.sound", "timing.shake", "timing.noise"}) cast.fields[f] = registry::Value::number(0.65);
    cast.fields["timing.effect"] = registry::Value::number(0.63);
    cast.fields["length"] = registry::Value::number(2.083);
    using registry::Value;
    // attr-gear R4: each release's members as the model gives them (keys in order)
    auto release = [](double t, double chance, int64_t min, int64_t max, bool consume, const char* skill) {
        Value el;
        el.kind = Value::Struct, el.keys = {"chance", "consume", "count.max", "count.min", "forbiddenSkill", "skill", "time"};
        el.list = {Value::number(chance), Value::boolean(consume), Value::integer(max), Value::integer(min), Value{},
                   skill ? Value::text(skill) : Value{}, Value::number(t)};
        return el;
    };
    cast.fields["releases"] = Value::of_list({release(0.65, 1, 1, 1, true, nullptr), release(0.65, 0.5, 1, 2, false, "game:skill_4475e8dd"),
                                              release(0.9, 0.25, 0, 1, true, nullptr)});
    std::vector<Value> impulses;
    for (size_t i = 0; i < 2; ++i) {
        Value el;
        el.kind = Value::Struct;
        el.keys = {"duration", "oriented.x", "oriented.y", "oriented.z", "time", "upright.x", "upright.y", "upright.z"};
        el.list = {Value::number(i ? 0.4 : 0.2), Value::number(1 + i * 3), Value::number(2 + i * 3), Value::number(3 + i * 3),
                   Value::number(0.3), Value::number(4 + i * 3), Value::number(5 + i * 3), Value::number(6 + i * 3)};
        impulses.push_back(std::move(el));
    }
    cast.fields["impulses"] = Value::of_list(std::move(impulses));
    auto object = [](const std::map<std::string, Value>& fields) {
        Value el; el.kind = Value::Struct;
        for (const auto& [key, value] : fields) el.keys.push_back(key), el.list.push_back(value);
        return el;
    };
    cast.fields["costs"] = Value::of_list({
        object({{"fuel", {}}, {"fuelCharges", {}}, {"ignore", Value::of_list({Value::text("stamina"), Value::text("fuel")})},
                {"mana", Value::integer(100)}, {"specialAbility", {}}, {"stamina", {}}, {"time", Value::number(0.65)}}),
        object({{"fuel", {}}, {"fuelCharges", {}}, {"ignore", Value::of_list({Value::text("mana")})},
                {"mana", {}}, {"specialAbility", {}}, {"stamina", {}}, {"time", Value::number(0.7)}})});
    cast.fields["buffs"] = Value::of_list({object({{"duration", Value::number(5)}, {"time", Value::number(0.4)}}),
                                          object({{"duration", {}}, {"time", Value::number(0.6)}})});
    cast.fields["timing.buff"] = Value::number(0.4);
    b.registries["abilities"].push_back(cast);
    turn.id = "game:turn";
    turn.fields["timing.release"] = registry::Value::number(0.2);
    b.registries["abilities"].push_back(turn);
    return b;
}

// stage() of registry_live_test.cpp with the gamedata hooks and entries
void gd_stage(const std::vector<PackFile>& files) {
    const registry::Schema& sc = registry_schema();
    std::vector<registry::ModInput> mods;
    for (const RegistrySection& s : registry_sections(files, sc)) {
        auto it = std::find_if(mods.begin(), mods.end(), [&](const registry::ModInput& m) { return m.id == s.mod; });
        if (it == mods.end()) mods.push_back({}), it = mods.end() - 1, it->id = s.mod;
        for (auto& b : s.batches) it->batches.push_back(b);
        for (auto& r : s.refused) it->refused.push_back(r);
    }
    RegistryLive in;
    in.schema = std::make_shared<const registry::Schema>(sc);
    in.on_world_thread = [](uint32_t) { return true; };
    in.regmap = g_regmap;
    in.base = gd_base();
    in.mods = mods;
    in.result = registry::compose(sc, in.base, {}, mods);
    in.report = [](const registry::Result& r, bool) { g_last_report = r, ++g_reports; };
    install_hooks(in);
    registry_live_install(std::move(in));
}
void gd_fresh(const std::vector<PackFile>& files = {}) {
    gd_world();
    gd_stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
}

std::string doc_of(const std::string& mod, const std::string& edits) { return "{\"ir\":1,\"mod\":\"" + mod + "\",\"stage\":\"alter\",\"edits\":" + edits + "}"; }
uint64_t begin_change(KilnOwner owner, const std::string& mod, const std::string& edits, uint32_t point = 4) {
    uint64_t h = 0;
    RegistryLiveReply reply;
    check(registry_live_begin(owner, mod, point, &h) == KILN_OK, "begin");
    check(registry_live_submit(owner, h, doc_of(mod, edits), &reply, nullptr) == KILN_OK, "submit");
    return h;
}
std::string read(const std::string& reg, const std::string& id, const std::string& field) {
    std::string v;
    return registry_live_read(reg, id, field, &v) == KILN_OK ? v : "ERR";
}
const std::string buff = R"("registry":"buffs","select":"game:buff_cdbe9c80",)";
const std::string cast = R"("registry":"abilities","select":"game:fire_cast",)";

void buff_duration_read_write_revert() {
    gd_fresh();
    RegistryLiveReply reply;
    check(read("buffs", "game:buff_cdbe9c80", "duration") == "10.0", "buffs.duration reads the record's time in seconds: " + read("buffs", "game:buff_cdbe9c80", "duration"));
    const int before = g_written;
    const auto h = begin_change(71, "a", "[{" + buff + R"("field":"duration","op":{"mul":2}}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(BUFF_AT + 8) == 20'000'000'000ll, "a relative edit writes 20 s in the game's nanoseconds");
    check(g_written > before, "kiln.gamedata is told after the flush (its buff mirror follows)");
    check(read("buffs", "game:buff_cdbe9c80", "duration") == "20.0", "read back through the registry");
    check(at<uint8_t>(BUFF_AT + 5) == 1 && at<uint8_t>(BUFF_AT + 4) == 3, "the record's other members are untouched");
    registry_live_revert(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Reverted && at<int64_t>(BUFF_AT + 8) == 10'000'000'000ll, "revert puts the game's time back");
}

void buff_stacking_enum() {
    gd_fresh();
    RegistryLiveReply reply;
    check(read("buffs", "game:buff_cdbe9c80", "stacking") == "\"refresh\"", "stacking reads ResetTime as refresh");
    const auto h = begin_change(71, "a", "[{" + buff + R"("field":"stacking","op":"replace"}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<uint8_t>(BUFF_AT + 5) == 3, "replace is the game's Replace (3)");
    const auto k = begin_change(72, "b", "[{" + buff + R"("field":"stacking","op":"keep"}])");
    registry_live_commit(72, k, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<uint8_t>(BUFF_AT + 5) == 0, "keep is the game's Invalid (0); the later change wins");
    registry_live_revert(72, k, &reply);
    check(at<uint8_t>(BUFF_AT + 5) == 3, "reverting the later change restores the earlier one");
    registry_live_revert(71, h, &reply);
    check(at<uint8_t>(BUFF_AT + 5) == 1, "and the game's");
    uint64_t bad = 0;
    RegistryLiveReply r2;
    check(registry_live_begin(73, "c", 4, &bad) == KILN_OK, "begin");
    registry_live_submit(73, bad, doc_of("c", "[{" + buff + R"("field":"kind","op":"food"}])"), &r2, nullptr);
    check(r2.accepted == 0 && at<uint8_t>(BUFF_AT + 4) == 3, "buffs.kind is read-only: refused, nothing written");
    registry_live_revert(73, bad, &r2);
}

void buff_pack_below_and_foreign_writer() {
    gd_fresh();
    RegistryLiveReply reply;
    // kiln.gamedata's own pack layer (an older path) on the same slot sets 12 s; the registry's relative edit composes over it
    uint8_t b[8];
    const int64_t twelve = 12'000'000'000ll;
    std::memcpy(b, &twelve, 8);
    set_owner_label(PACK, "pack oldbuffs");
    store_put(PACK, kPackSeq, GD_BUFFS, BUFF, 1, -1, A(BUFF_AT + 8), 8, b, "oldbuffs: content/a.json");
    std::string ferr;
    store_flush(&ferr);
    check(at<int64_t>(BUFF_AT + 8) == twelve, "the pack's 12 s");
    const auto h = begin_change(71, "a", "[{" + buff + R"("field":"duration","op":{"add":3}}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(BUFF_AT + 8) == 15'000'000'000ll, "registry +3 s over the pack's 12 s");
    mem<int64_t>(BUFF_AT + 8, 99'000'000'000ll);  // another writer after Kiln's layer
    registry_live_revert(71, h, &reply);
    check(at<int64_t>(BUFF_AT + 8) == 99'000'000'000ll, "compare-before-write: a revert keeps another writer's bytes");
}

void ability_release_moves_the_moment() {
    gd_fresh();
    RegistryLiveReply reply;
    check(read("abilities", "game:fire_cast", "timing.release") == "0.65", "timing.release reads the first spawn's time: " + read("abilities", "game:fire_cast", "timing.release"));
    const int before = g_written;
    const auto h = begin_change(71, "a", "[{" + cast + R"("field":"timing.release","op":0.45}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(SPAWN0) == 450'000'000ll && at<int64_t>(SPAWN1) == 450'000'000ll,
          "the first spawn and the spawn at the same moment move to 0.45 s");
    check(at<int64_t>(SPAWN2) == 900'000'000ll && at<int64_t>(PAY0) == 650'000'000ll, "a later spawn and an event of another kind stay");
    check(g_written > before, "kiln.gamedata is told after the flush (it keeps the events sorted)");
    check(read("abilities", "game:fire_cast", "timing.release") == "0.45", "read back");
    const auto m = begin_change(72, "b", "[{" + cast + R"("field":"timing.release","op":{"mul":2}}])");
    registry_live_commit(72, m, &reply);
    check(at<int64_t>(SPAWN0) == 900'000'000ll && at<int64_t>(SPAWN1) == 900'000'000ll, "a later relative edit composes on 0.45 for the whole moment");
    registry_live_revert(72, m, &reply);
    registry_live_revert(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Reverted && at<int64_t>(SPAWN0) == 650'000'000ll && at<int64_t>(SPAWN1) == 650'000'000ll,
          "revert puts both back");
    const auto c = begin_change(73, "c", "[{" + cast + R"("field":"timing.cost","op":0.5}])");
    registry_live_commit(73, c, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(PAY0) == 500'000'000ll && at<int64_t>(SPAWN0) == 650'000'000ll,
          "timing.cost moves the payment alone");
    registry_live_revert(73, c, &reply);
}

// dev.32 J1b (review-j1's write-first list): the notifier and noise moments SpellTweaks edits by kiln.gamedata paths are registry
// fields: each moves its own event alone, reads back and reverts; the other kinds stay
void ability_sound_effect_shake_and_noise_moments() {
    gd_fresh();
    RegistryLiveReply reply;
    const std::pair<const char*, size_t> moments[] = {{"timing.sound", SFX0}, {"timing.effect", VFX0}, {"timing.shake", SHAKE0}, {"timing.noise", NOISE0}};
    int n = 80;
    for (const auto& [field, addr] : moments) {
        const std::string was = read("abilities", "game:fire_cast", field);
        check(was == (addr == VFX0 ? "0.63" : "0.65"), std::string(field) + " reads its first event's time: " + was);
        const auto h = begin_change(n, "a", "[{" + cast + R"("field":")" + field + R"(","op":0.4}])");
        registry_live_commit(n, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(addr) == 400'000'000ll, std::string(field) + " moves its event to 0.4 s");
        for (const auto& [other, oaddr] : moments)
            if (oaddr != addr) check(at<int64_t>(oaddr) == (oaddr == VFX0 ? 630'000'000ll : 650'000'000ll), std::string(field) + " leaves " + other + " alone");
        check(at<int64_t>(SPAWN0) == 650'000'000ll && at<int64_t>(PAY0) == 650'000'000ll, std::string(field) + " leaves the spawn and the payment alone");
        check(read("abilities", "game:fire_cast", field) == "0.4", std::string(field) + " reads back");
        registry_live_revert(n, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Reverted && at<int64_t>(addr) == (addr == VFX0 ? 630'000'000ll : 650'000'000ll), std::string(field) + " reverts");
        ++n;
    }
    // the turn has none of them: refused for that entry alone at an entry point, read as null
    check(read("abilities", "game:turn", "timing.sound") == "null", "an ability without a sound reads null: " + read("abilities", "game:turn", "timing.sound"));
}

void ability_without_the_moment_refuses_that_entry() {
    gd_fresh();
    RegistryLiveReply reply;
    const std::string all = R"([{"registry":"abilities","select":"game:*","field":"timing.cost","op":0.3}])";
    const auto manual = begin_change(70, "m", all, 4);
    registry_live_commit(70, manual, &reply);
    check(reply.outcome == RegistryLiveOutcome::Refused && at<int64_t>(PAY0) == 650'000'000ll, "a Manual transaction stays all-or-nothing");
    const auto h = begin_change(71, "a", all, 2);
    check(registry_live_commit(71, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied && reply.accepted == 1 && reply.refused == 1,
          "an entry point applies the ability that has the moment and refuses the other");
    check(at<int64_t>(PAY0) == 300'000'000ll, "the cast's payment moved");
    check(reply.reason.find("no such moment") != std::string::npos, "the refusal says why in Kiln words: " + reply.reason);
    registry_live_revert(71, h, &reply);
}

// registry trial merge: on the one gamedata-section writer an ability without an event of the kind has no value of the field
// (only some abilities have one), as a creature without a component: a read of it in a world is null, as its base reads it, never
// an unreadable field that fails a mod's whole pass; a read of one that has it still reads its time
void ability_without_the_moment_reads_null() {
    gd_fresh();
    std::string v;
    check(registry_live_read("abilities", "game:turn", "timing.cost", &v) == KILN_OK && v == "null", "the turn has no payment: null (" + v + ")");
    check(read("abilities", "game:fire_cast", "timing.cost") == "0.65", "the cast's payment reads its time");
}

void data_section_binds_at_world_load() {
    g_files = {{"a/content/spells.json", R"({"registry":{"alter":[
        {"registry":"abilities","select":"game:fire_cast","field":"timing.release","op":0.45},
        {"registry":"buffs","select":"game:buff_cdbe9c80","field":"duration","op":30}]}})"}};
    const auto files = files_of({{"a", "a/content/spells.json"}});
    gd_fresh(files);
    check(at<int64_t>(SPAWN0) == 450'000'000ll && at<int64_t>(SPAWN1) == 450'000'000ll && at<int64_t>(BUFF_AT + 8) == 30'000'000'000ll,
          "a data pack's registry section binds both registries at world load");
    g_files["a/content/spells.json"] = "{}";
    apply_registry_files(files);
    check(at<int64_t>(SPAWN0) == 650'000'000ll && at<int64_t>(BUFF_AT + 8) == 10'000'000'000ll, "a reload without the section leaves nothing behind");
    g_files.clear();
}

// registry-followups 1 over dev.32's registries: kiln.gamedata's own code layer (gamedata_api.cpp: "<label>: buffs buff_<id>.<path>",
// "<label>: sequences <name>.<path>") on a buff's or an ability's slot is named in Kiln words, never the game's entry and member.
void gamedata_code_writers_in_kiln_words() {
    g_files = {{"m/content/a.json", R"({"registry":{"alter":[
        {"registry":"buffs","select":"game:buff_cdbe9c80","field":"duration","op":{"mul":2}},
        {"registry":"abilities","select":"game:fire_cast","field":"timing.release","op":0.45}]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    gd_fresh(files);
    set_owner_label(45, "mod spelltweaks");
    const int64_t nine = 9'000'000'000ll, half = 500'000'000ll;
    uint8_t b[8];
    std::memcpy(b, &nine, 8);
    check(store_put(45, next_code_seq(), GD_BUFFS, BUFF, 1, -1, A(BUFF_AT + 8), 8, b, "mod spelltweaks: buffs buff_cdbe9c80.defaultLifeTime"), "code layer on the buff");
    std::memcpy(b, &half, 8);
    check(store_put(45, next_code_seq(), GD_SEQUENCES, CAST, 4, -1, A(SPAWN0), 8, b, "mod spelltweaks: sequences Fire_Cast.events[SpawnEntityEvent#0].time"),
          "code layer on the cast");
    store_flush(nullptr);
    apply_registry_files(files);
    for (const auto& [ref, place] : {std::pair{registry::FieldRef{"buffs", "game:buff_cdbe9c80", "duration"}, "spelltweaks: buffs[game:buff_cdbe9c80].duration"},
                                     std::pair{registry::FieldRef{"abilities", "game:fire_cast", "timing.release"}, "spelltweaks: abilities[game:fire_cast].timing.release"}}) {
        const auto row = json_field(ref);
        registry::json code;
        for (const auto& w : row["writers"])
            if (w["kind"] == "code") code = w;
        check(!code.is_null() && code["who"] == place && code["mod"] == "spelltweaks", "the mod and the Kiln place: " + row["writers"].dump());
        check(row.dump().find("defaultLifeTime") == std::string::npos && row.dump().find("SpawnEntityEvent") == std::string::npos &&
                  row.dump().find("Fire_Cast") == std::string::npos,
              "no game entry or member name in the row: " + row.dump());
    }
    g_files.clear();
}

// review of dev.32 (P45): a stacking value this build's buffs lack is refused in Kiln words: the field, never the game's value
void buff_stacking_value_missing_names_the_kiln_field() {
    gd_fresh();
    g_no_replace_at_end = true;  // a build whose buffs have no ReplaceAtEnd: the slot's enum as kiln.gamedata gives it then
    g_gd_sections[KILN_GD_BUFFS].slots[{BUFF, "applyType"}].f.en = apply_types();
    RegistryLiveReply reply;
    const auto h = begin_change(71, "a", "[{" + buff + R"("field":"stacking","op":"replaceAtEnd"}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Refused && at<uint8_t>(BUFF_AT + 5) == 1, "refused, nothing written: " + reply.reason);
    check(reply.reason.find("\"replaceAtEnd\" is not a value of buffs.stacking on this game build") != std::string::npos,
          "the refusal names the Kiln field: " + reply.reason);
    check(reply.reason.find("ReplaceAtEnd") == std::string::npos, "never the game's value: " + reply.reason);
}

// review of dev.32 (P17, P44): every event of a moment is the field's slot. A write of the second spawn that fails takes the
// whole change back (never a moment moved in part reported applied), named by the Kiln field; another writer on it after Kiln's
// layer is named by the Kiln field too.
void ability_moment_is_written_whole() {
    gd_fresh();
    RegistryLiveReply reply;
    const auto h = begin_change(71, "a", "[{" + cast + R"("field":"timing.release","op":0.45}])");
    g_fail_addrs = {A(SPAWN1)};
    registry_live_commit(71, h, &reply);
    g_fail_addrs.clear();
    check(reply.outcome == RegistryLiveOutcome::Refused && at<int64_t>(SPAWN0) == 650'000'000ll && at<int64_t>(SPAWN1) == 650'000'000ll,
          "a moment written in part is rolled back whole: " + reply.reason + " (" + std::to_string(at<int64_t>(SPAWN0)) + ")");
    check(reply.reason.find("abilities[game:fire_cast].timing.release") != std::string::npos, "the failure names the Kiln field: " + reply.reason);
    g_files = {{"a/content/spells.json", R"({"registry":{"alter":[{"registry":"abilities","select":"game:fire_cast","field":"timing.release","op":0.45}]}})"}};
    const auto files = files_of({{"a", "a/content/spells.json"}});
    gd_fresh(files);
    check(at<int64_t>(SPAWN1) == 450'000'000ll, "the pack moves the moment");
    mem<int64_t>(SPAWN1, 777'000'000ll);  // another writer on the second spawn
    apply_registry_files(files);           // a pack reload
    check(at<int64_t>(SPAWN1) == 777'000'000ll, "the other writer's value stays");
    check(reported("abilities[game:fire_cast].timing.release was written by another writer after Kiln's layer"), "the skipped row names the Kiln field");
    const auto c = begin_change(72, "b", "[{" + cast + R"("field":"timing.release","op":0.4}])");
    registry_live_commit(72, c, &reply);
    check(reply.outcome == RegistryLiveOutcome::Skipped, "a change over the moment another writer holds part of is skipped, never applied in part: " +
                                                             std::string(reply.outcome == RegistryLiveOutcome::Applied ? "Applied" : "other"));
    g_files.clear();
}

// review-int (the registry trial merge x LOOT-2): a re-authored pass's turn, prepared off the world tick and landed in one flush
// (registry_live_prepare, registry_live_install_turn), tells kiln.gamedata after that flush as every other write of the live
// back-end does (gd_section_written: an ability's events sorted again, the buff mirror following the game's records, the
// modified list for the content sync). The landing flushed without it: a Registry.Reauthor pass that moved an ability's moment
// left the events list out of the game's order, and one that changed a buff left Kiln's copy of the buffs behind.
void a_reauthored_turn_tells_gamedata_after_its_flush() {
    gd_fresh();
    RegistryLiveReply reply;
    const auto h = begin_change(71, "a", "[{" + cast + R"("field":"timing.release","op":0.45},{)" + buff + R"("field":"duration","op":20}])", 2);
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(SPAWN0) == 450'000'000ll && at<int64_t>(BUFF_AT + 8) == 20'000'000'000ll,
          "the pass's first turn: the moment at 0.45 s, the buff 20 s");
    const int before = g_written;
    uint64_t ticket = 0;
    uint32_t stale = 0;
    const std::string next = "[{" + cast + R"("field":"timing.release","op":0.3},{)" + buff + R"("field":"duration","op":25}])";
    check(registry_live_prepare({{71, "a", KILN_REGISTRY_LIVE_WORLD_LOAD, doc_of("a", next)}}, {{71, h}}, registry_live_epoch(), &ticket, &stale) == KILN_OK && stale == 0,
          "the re-authored pass's turn is prepared");
    std::vector<RegistryLiveReply> replies;
    std::vector<uint64_t> handles;
    check(registry_live_install_turn(ticket, 0, &replies, &handles, &stale) == KILN_OK && stale == 0 && replies.size() == 2 &&
              replies[0].outcome == RegistryLiveOutcome::Applied && replies[1].outcome == RegistryLiveOutcome::Reverted,
          "and lands in one step");
    check(at<int64_t>(SPAWN0) == 300'000'000ll && at<int64_t>(SPAWN1) == 300'000'000ll && at<int64_t>(SPAWN2) == 900'000'000ll &&
              at<int64_t>(BUFF_AT + 8) == 25'000'000'000ll,
          "the moment moved to 0.3 s, the buff 25 s");
    check(g_written > before, "kiln.gamedata is told after the landed turn's flush (" + std::to_string(g_written - before) + " times)");
    registry_live_revert(71, handles.empty() ? 0 : handles[0], &reply);
    check(at<int64_t>(SPAWN0) == 650'000'000ll && at<int64_t>(BUFF_AT + 8) == 10'000'000'000ll, "its revert puts the game's values back");
}

// dev.32 round 2: buffs.magnitude is the buff's one whole or fractional config (as perks.value): the burn's fire damage per tick, a
// Sint32 (whole numbers only: a fraction is refused with not_exact, never rounded); the rested buff holds none: null, refused alone
const std::string burn = R"("registry":"buffs","select":"game:buff_748645cd",)";
double num(const std::string& v) {
    try { return std::stod(v); } catch (...) { return -12345; }
}
void buff_magnitude_read_write_revert() {
    gd_fresh();
    RegistryLiveReply reply;
    check(num(read("buffs", "game:buff_748645cd", "magnitude")) == 3, "the burn's magnitude reads its fire damage: " + read("buffs", "game:buff_748645cd", "magnitude"));
    const auto h = begin_change(71, "a", "[{" + burn + R"("field":"magnitude","op":{"mul":2}}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int32_t>(BURN_DAMAGE) == 6, "a relative edit writes 6 into the Sint32 config: " + reply.reason);
    check(num(read("buffs", "game:buff_748645cd", "magnitude")) == 6, "read back");
    check(at<int64_t>(BURN_WAIT) == 900'000'000ll, "the burn's other configs are untouched");
    registry_live_revert(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Reverted && at<int32_t>(BURN_DAMAGE) == 3, "revert puts the game's 3 back");
    const auto f = begin_change(72, "b", "[{" + burn + R"("field":"magnitude","op":2.5}])");
    registry_live_commit(72, f, &reply);
    check(reply.outcome == RegistryLiveOutcome::Refused && at<int32_t>(BURN_DAMAGE) == 3 && reply.reason.find("not_exact: ") != std::string::npos,
          "a fraction on a whole-number amount is refused, never rounded: " + reply.reason);
    registry_live_revert(72, f, &reply);
    std::string v;
    check(registry_live_read("buffs", "game:buff_cdbe9c80", "magnitude", &v) == KILN_OK && v == "null", "the rested buff holds no amount: null (" + v + ")");
    const auto r = begin_change(73, "c", "[{" + buff + R"("field":"magnitude","op":5}])");
    registry_live_commit(73, r, &reply);
    check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("has no value") != std::string::npos, "an edit of it is refused, said so: " + reply.reason);
    registry_live_revert(73, r, &reply);
}

// dev.32 round 2: buffs.tick.interval is the time config the buff's Impact program waits on between ticks (regmap "programs", by the
// program's GUID the record holds): the burn's; a buff whose program Kiln does not map, or whose record does not carry the time,
// has none (null; refused for that buff alone at an entry point)
void buff_tick_interval_by_program() {
    gd_fresh();
    RegistryLiveReply reply;
    check(read("buffs", "game:buff_748645cd", "tick.interval") == "0.9", "the burn's tick interval reads its wait: " + read("buffs", "game:buff_748645cd", "tick.interval"));
    const auto h = begin_change(71, "a", "[{" + burn + R"("field":"tick.interval","op":0.5}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(BURN_WAIT) == 500'000'000ll, "0.5 s in the game's nanoseconds: " + reply.reason);
    check(at<int32_t>(BURN_DAMAGE) == 3, "the damage stays");
    registry_live_revert(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Reverted && at<int64_t>(BURN_WAIT) == 900'000'000ll, "revert");
    std::string v;
    check(registry_live_read("buffs", "game:buff_cdbe9c80", "tick.interval", &v) == KILN_OK && v == "null", "a program Kiln does not map: null (" + v + ")");
    const std::string all = R"([{"registry":"buffs","select":"game:*","field":"tick.interval","op":{"mul":2}}])";
    const auto e = begin_change(72, "b", all, 2);
    check(registry_live_commit(72, e, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied && reply.accepted == 1 && reply.refused == 1,
          "an entry point doubles the burn's interval and refuses the other buff alone");
    check(at<int64_t>(BURN_WAIT) == 1'800'000'000ll && reply.reason.find("has no number to change here") != std::string::npos,
          "a relative edit has no number to change on the other buff (as on a creature without a value): " + reply.reason);
    registry_live_revert(72, e, &reply);
    const auto a = begin_change(73, "c", R"([{"registry":"buffs","select":"game:*","field":"tick.interval","op":0.4}])", 2);
    check(registry_live_commit(73, a, &reply) == KILN_OK && reply.accepted == 1 && reply.refused == 1 && at<int64_t>(BURN_WAIT) == 400'000'000ll &&
              reply.reason.find("this buff has no value of this field") != std::string::npos,
          "an absolute edit: the binder refuses the other buff alone, in Kiln words: " + reply.reason);
    registry_live_revert(73, a, &reply);
    g_gd_sections[KILN_GD_BUFFS].absent.insert({BURN, "impactValues.0x765574f2"});  // a burn record without its own wait
    check(registry_live_read("buffs", "game:buff_748645cd", "tick.interval", &v) == KILN_OK && v == "null", "a record without the time: null (" + v + ")");
}

// dev.32 R2d: buffs.configs, the raw map, on the one gamedata-section writer: a key's own config written, read back, reverted; a
// fraction on a whole-number config refused (not_exact); an enum config by its game name; a reference read, never written; a key
// the buff does not carry refused (that buff alone at an entry point); the whole map read with the live values
void buff_raw_map_key_read_write_revert() {
    gd_fresh();
    RegistryLiveReply reply;
    check(num(read("buffs", "game:buff_748645cd", "configs.0x33333333")) == 7, "a key reads its config: " + read("buffs", "game:buff_748645cd", "configs.0x33333333"));
    const auto h = begin_change(71, "a", "[{" + burn + R"("field":"configs.0x33333333","op":{"add":2}}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int32_t>(BURN_EXTRA) == 9, "a relative edit of a Sint32 config writes 9: " + reply.reason);
    check(num(read("buffs", "game:buff_748645cd", "configs.0x33333333")) == 9, "read back");
    const auto whole = registry::json::parse(read("buffs", "game:buff_748645cd", "configs"), nullptr, false);
    check(whole.is_object() && whole["0x33333333"]["value"] == 9 && whole["0x33333333"]["kind"] == "sint32" && whole["0xfe2ff8bc"]["value"] == 3 &&
              whole["0xe5254945"]["value"] == "Small" && whole["0xe5254945"]["values"].size() == 3,
          "the whole map reads each key's live value with its kind: " + whole.dump());
    check(whole["0xfe2ff8bc"].value("field", "") == "magnitude" && whole["0x765574f2"].value("field", "") == "tick.interval" &&
              !whole["0x33333333"].contains("field"),
          "review: a key that is a named field's place says which (\"field\"); a key of its own says none: " + whole.dump());
    check(at<int32_t>(BURN_DAMAGE) == 3 && at<int64_t>(BURN_WAIT) == 900'000'000ll && at<uint8_t>(BURN_PUSH) == 1, "the buff's other configs are untouched");
    registry_live_revert(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Reverted && at<int32_t>(BURN_EXTRA) == 7, "revert puts the game's 7 back");
    const auto f = begin_change(72, "b", "[{" + burn + R"("field":"configs.0x33333333","op":7.5}])");
    registry_live_commit(72, f, &reply);
    check(reply.outcome == RegistryLiveOutcome::Refused && at<int32_t>(BURN_EXTRA) == 7 && reply.reason.find("not_exact: ") != std::string::npos,
          "a fraction on a whole-number config is refused, never rounded: " + reply.reason);
    registry_live_revert(72, f, &reply);
    const auto e = begin_change(73, "c", "[{" + burn + R"("field":"configs.0xe5254945","op":"Big"}])");
    registry_live_commit(73, e, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<uint8_t>(BURN_PUSH) == 2 && read("buffs", "game:buff_748645cd", "configs.0xe5254945") == "\"Big\"",
          "an enum config takes the game's value name: " + reply.reason);
    registry_live_revert(73, e, &reply);
    check(at<uint8_t>(BURN_PUSH) == 1, "and reverts");
    for (const auto& [edit, word] : {std::pair{R"("field":"configs.0x5adb2644","op":"x"})", "read, not written"},
                                     std::pair{R"("field":"configs.0xe5254945","op":"Huge"})", "configs.0xe5254945"},
                                     std::pair{R"("field":"configs.0x44444444","op":1})", "carries no config 0x44444444"}}) {
        uint64_t x = 0;
        RegistryLiveReply r2;
        check(registry_live_begin(74, "d", 4, &x) == KILN_OK, "begin");
        registry_live_submit(74, x, doc_of("d", "[{" + burn + edit + "]"), &r2, nullptr);
        registry_live_commit(74, x, &r2);
        check(r2.outcome != RegistryLiveOutcome::Applied && r2.reason.find(word) != std::string::npos, std::string("refused, said so: ") + r2.reason);
        registry_live_revert(74, x, &r2);
    }
    check(at<uint8_t>(BURN_PUSH) == 1, "nothing of the refused edits was written");
    const auto all = begin_change(75, "e", R"([{"registry":"buffs","select":"game:*","field":"configs.0x33333333","op":8}])", 2);
    check(registry_live_commit(75, all, &reply) == KILN_OK && reply.accepted == 1 && reply.refused == 1 && at<int32_t>(BURN_EXTRA) == 8 &&
              reply.reason.find("carries no config") != std::string::npos,
          "an entry point sets the burn's key and refuses the buff without it alone: " + reply.reason);
    registry_live_revert(75, all, &reply);
    std::string v;
    check(registry_live_read("buffs", "game:buff_cdbe9c80", "configs.0x33333333", &v) == KILN_OK && v == "null", "a key the buff does not carry reads null (" + v + ")");
    check(registry_live_read("buffs", "game:buff_cdbe9c80", "configs", &v) == KILN_OK && v == "{}", "a buff without configs: an empty map (" + v + ")");
}

// dev.32 R2d: a key that is the buff's magnitude is that field: one slot, one chain, both orders; later wins, the report names both
void buff_raw_map_key_is_its_named_field() {
    for (const bool raw_first : {false, true}) {
        gd_fresh();
        RegistryLiveReply reply;
        const std::string named = "[{" + burn + R"("field":"magnitude","op":5}])", raw = "[{" + burn + R"("field":"configs.0xfe2ff8bc","op":6}])";
        const auto first = begin_change(71, raw_first ? "r" : "n", raw_first ? raw : named);
        registry_live_commit(71, first, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied, "the first edit: " + reply.reason);
        const auto second = begin_change(72, raw_first ? "n" : "r", raw_first ? named : raw);
        registry_live_commit(72, second, &reply);
        const int32_t later = raw_first ? 5 : 6, earlier = raw_first ? 6 : 5;
        check(reply.outcome == RegistryLiveOutcome::Applied && at<int32_t>(BURN_DAMAGE) == later, "the later edit wins on the one config: " + std::to_string(at<int32_t>(BURN_DAMAGE)));
        check(num(read("buffs", "game:buff_748645cd", "magnitude")) == later && num(read("buffs", "game:buff_748645cd", "configs.0xfe2ff8bc")) == later,
              "both names read the one value");
        registry_live_publish();  // the landed change's registry.json (built off the world tick otherwise)
        const auto row = json_field({"buffs", "game:buff_748645cd", "magnitude"});
        size_t regs = 0, raws = 0;
        for (const auto& w : row["writers"])
            if (w["kind"] == "registry") ++regs, raws += w.value("rawMap", "") == "configs.0xfe2ff8bc";
        bool key_row = false;
        const auto doc = registry::report_json(registry_schema(), g_last_report, {});
        for (const auto& r : doc.at("fields"))
            key_row = key_row || r.at("field") == "configs.0xfe2ff8bc";
        check(regs == 2 && raws == 1 && !key_row,
              "registry.json: the magnitude's one row holds both writers, the raw one with its key; no row of the key: " + row.dump());
        registry_live_revert(72, second, &reply);
        check(at<int32_t>(BURN_DAMAGE) == earlier, "reverting the later edit leaves the earlier one's value");
        registry_live_revert(71, first, &reply);
        check(at<int32_t>(BURN_DAMAGE) == 3, "and then the game's");
    }
}

// review of R2d: the base says which raw keys are a named field's place from the game's own records (the burn's program waits on
// 0x765574f2, its one amount is 0xfe2ff8bc); a data pack can switch a buff's program (kiln.gamedata "impact") or give it another
// amount, so in a world the named field can sit at another key. A raw key's edit is never written into another config, a key and a
// named field never both write one config, and a key reads its own config.
void buff_raw_map_key_after_a_pack_moved_the_named_field() {
    gd_fresh();
    RegistryLiveReply reply;
    for (int i = 0; i < 16; ++i) mem<uint8_t>(BURN_PROG + i, SHOCK_PROGRAM[i]);  // a pack switched the burn to a shock-like program
    const auto a = begin_change(71, "r", "[{" + burn + R"("field":"configs.0x765574f2","op":0.5}])");
    registry_live_commit(71, a, &reply);
    check(at<int64_t>(BURN_SHOCK_WAIT) == 200'000'000ll, "a raw edit of 0x765574f2 is never written into 0xe21b4b72 (the moved tick interval): " +
                                                         std::to_string(at<int64_t>(BURN_SHOCK_WAIT)));
    check(reply.outcome == RegistryLiveOutcome::Refused && at<int64_t>(BURN_WAIT) == 900'000'000ll && reply.reason.find("configs.0x765574f2") != std::string::npos,
          "...it is refused for this buff, named (loud, never a guess): " + reply.reason);
    registry_live_revert(71, a, &reply);
    check(read("buffs", "game:buff_748645cd", "tick.interval") == "0.2", "the tick interval follows the record's program: " + read("buffs", "game:buff_748645cd", "tick.interval"));
    check(read("buffs", "game:buff_748645cd", "configs.0x765574f2") == "0.9", "a key the base calls the tick interval reads its own config, not the moved field's: " +
                                                                                  read("buffs", "game:buff_748645cd", "configs.0x765574f2"));
    const auto whole = registry::json::parse(read("buffs", "game:buff_748645cd", "configs"), nullptr, false);
    check(whole.is_object() && whole["0x765574f2"]["value"] == 0.9 && whole["0xe21b4b72"]["value"] == 0.2 && !whole["0x765574f2"].contains("field"),
          "the whole map reads each config as it is, the moved field's old key no longer marked as it: " + whole.dump());
    for (const bool named_first : {true, false}) {
        gd_fresh();
        for (int i = 0; i < 16; ++i) mem<uint8_t>(BURN_PROG + i, SHOCK_PROGRAM[i]);
        const std::string named = "[{" + burn + R"("field":"tick.interval","op":0.5}])", raw = "[{" + burn + R"("field":"configs.0xe21b4b72","op":0.3}])";
        const auto first = begin_change(72, named_first ? "n" : "r", named_first ? named : raw);
        registry_live_commit(72, first, &reply);
        const auto second = begin_change(73, named_first ? "r" : "n", named_first ? raw : named);
        registry_live_commit(73, second, &reply);
        // one config, one writer: the named field's (the stable tier); the raw key at its place is refused, named
        check(at<int64_t>(BURN_SHOCK_WAIT) == 500'000'000ll, std::string(named_first ? "named first" : "raw first") +
                                                             ": the named field writes its config, the raw key at its place does not: " + std::to_string(at<int64_t>(BURN_SHOCK_WAIT)));
        check(read("buffs", "game:buff_748645cd", "configs.0xe21b4b72") == "0.5" && read("buffs", "game:buff_748645cd", "tick.interval") == "0.5",
              "both names read the one value");
        registry_live_publish();
        const auto doc = registry::report_json(registry_schema(), g_last_report, {});
        bool refused_key = false;
        for (const auto& r : doc.at("refused"))
            refused_key = refused_key || (r.value("reason", "").find("configs.0xe21b4b72 is buffs.tick.interval") != std::string::npos);
        check(refused_key, "registry.json refuses the raw key, naming the field whose place it is in this world: " + doc.at("refused").dump());
        registry_live_revert(73, second, &reply);
        registry_live_revert(72, first, &reply);
        check(at<int64_t>(BURN_SHOCK_WAIT) == 200'000'000ll && at<int64_t>(BURN_WAIT) == 900'000'000ll, "and the game's values come back");
    }
    gd_fresh();
    g_gd_sections[KILN_GD_BUFFS].shown[BURN] = "several";  // a pack gave the burn a second amount: no one magnitude in this world
    check(num(read("buffs", "game:buff_748645cd", "configs.0xfe2ff8bc")) == 3, "the key the base calls the magnitude reads its own config: " +
                                                                              read("buffs", "game:buff_748645cd", "configs.0xfe2ff8bc"));
    check(registry::json::parse(read("buffs", "game:buff_748645cd", "configs"), nullptr, false).is_object(), "and the whole map reads");
    g_gd_sections[KILN_GD_BUFFS].shown[BURN] = "impactValues.0xfe2ff8bc";
}

// dev.32 round 2: abilities.length is the first part's length, read at each start
void ability_length_read_write_revert() {
    gd_fresh();
    RegistryLiveReply reply;
    check(read("abilities", "game:fire_cast", "length") == "2.083", "the cast's length: " + read("abilities", "game:fire_cast", "length"));
    const auto h = begin_change(71, "a", "[{" + cast + R"("field":"length","op":1.5}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(CAST_LENGTH) == 1'500'000'000ll, "1.5 s: " + reply.reason);
    check(at<int64_t>(SPAWN0) == 650'000'000ll, "the events stay");
    registry_live_revert(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Reverted && at<int64_t>(CAST_LENGTH) == 2'083'000'000ll, "revert");
}

// live-balance 2: synthetic now-timing schema/mappings only. The committed balance rows remain boot/restart.
constexpr size_t BALANCE_AT = 0x58000, ALTARS_AT = BALANCE_AT + 0x300;
constexpr uint32_t BALANCE_ID = 0xba1a0001, GD_BALANCE = 16 + KILN_GD_BALANCE;
const std::string balance = R"("registry":"balance","select":"game:balance",)";
struct BalanceScalar { const char* field; size_t offset; bool floating; };
const BalanceScalar balance_scalars[] = {
    {"xpCurve.start", 0x74, false}, {"xpCurve.end", 0x78, false}, {"xpCurve.levelMax", 0x0c, false},
    {"xpCurve.seed", 0xd4, false}, {"xpCurve.fromKnowledge", 0x80, false}, {"levelCap", 0x10, false},
    {"skillPointsPerLevel", 0xb4, false}, {"fogResistance.base", 0x64, false}, {"fogResistance.perFlameLevel", 0x68, false},
    {"durability.start", 0x234, true}, {"durability.growth", 0x238, true},
    {"rarityDurability.common", 0x220, true}, {"rarityDurability.uncommon", 0x224, true}, {"rarityDurability.rare", 0x228, true},
    {"rarityDurability.epic", 0x22c, true}, {"rarityDurability.legendary", 0x230, true},
    {"socketChance.common", 0x1ec, true}, {"socketChance.uncommon", 0x1f0, true}, {"socketChance.rare", 0x1f4, true},
    {"socketChance.epic", 0x1f8, true}, {"socketChance.legendary", 0x1fc, true},
    {"unlockCost.seed", 0xe0, false}, {"unlockCost.creep", 0xe4, true}, {"unlockCost.weapons", 0xf0, true},
    {"unlockCost.armor", 0xf4, true}, {"unlockCost.rings", 0xf8, true},
};
std::vector<uint8_t> balance_bytes() { return {g_arena + BALANCE_AT, g_arena + BALANCE_AT + 0x400}; }
std::string balance_edit(const std::string& field, const std::string& op) {
    return "[{" + balance + "\"field\":\"" + field + "\",\"op\":" + op + "}]";
}
void balance_fresh(bool storage_bounds = false) {
    gd_world();
    auto schema = std::make_shared<registry::Schema>(registry_schema());
    auto maps = std::make_shared<registry::map::RegMap>(*g_regmap);
    RegistryLive in;
    in.schema = schema, in.regmap = maps;
    in.on_world_thread = [](uint32_t) { return true; };
    in.generations = {{"new", 1}};
    in.base = gd_base();
    in.ids["balance|game:balance"] = "82706b40-61b1-4b8f-8b23-dcec6971bda1";
    registry::BaseModel::Entry base_balance;
    base_balance.id = "game:balance";
    GdSectionFake& B = g_gd_sections[KILN_GD_BALANCE];
    B = {};
    Entry entry;
    entry.id = BALANCE_ID, entry.addr = A(BALANCE_AT), entry.name = "Balance";
    B.entries[in.ids.at("balance|game:balance")] = entry;
    int32_t field_index = 100;
    auto activate = [&](const std::string& field) -> registry::FieldSpec& {
        auto& spec = schema->registries.at("balance").fields.at(field);
        spec.applies = registry::Applies::Now;
        maps->registries.at("balance").rows.at(field).backend = registry::map::Backend::Live;
        in.decoded.insert("balance." + field);
        return spec;
    };
    for (const auto& leaf : balance_scalars) {
        auto& spec = activate(leaf.field);
        if (storage_bounds) spec.min.reset(), spec.max.reset();
        const auto& row = maps->registries.at("balance").rows.at(leaf.field);
        Field f = fld(row.paths.at(0).c_str(), 0, 4, leaf.floating ? KILN_CV_FLOAT : KILN_CV_INT);
        B.slots[{BALANCE_ID, row.paths.at(0)}] = slot(A(BALANCE_AT + leaf.offset), f, GD_BALANCE, BALANCE_ID, field_index++);
        if (leaf.floating) mem<float>(BALANCE_AT + leaf.offset, 1.0f);
        else mem<uint32_t>(BALANCE_AT + leaf.offset, 10);
        base_balance.fields[leaf.field] = leaf.floating ? registry::Value::number(1) : registry::Value::integer(10);
    }
    for (const auto& [field, path, n, data, width] : {
             std::tuple{"xpPerLevel", "experienceNeedPerLevel", 5u, BALANCE_AT + 0x1d8, uint8_t(4)},
             std::tuple{"altarsPerFlameLevel", "altarsPerFlameLevel", 8u, ALTARS_AT, uint8_t(1)}}) {
        auto& spec = activate(field);
        // Broader synthetic constraints exercise the live binder's physical bounds and length checks, not the IR's guards.
        spec.ops = registry::FieldOps::Any, spec.fixed_length = 0, spec.length_field.clear(), spec.min.reset(), spec.max.reset();
        B.lists[{BALANCE_ID, path}] = n;
        std::vector<registry::Value> values;
        for (uint32_t i = 0; i < n; ++i) {
            const std::string member = std::string(path) + "[" + std::to_string(i) + "]";
            Field f = fld(member.c_str(), 0, width, KILN_CV_INT);
            B.slots[{BALANCE_ID, member}] = slot(A(data + i * width), f, GD_BALANCE, BALANCE_ID, field_index++);
            if (width == 4) mem<uint32_t>(data + i * width, 100 * (i + 1));
            else mem<uint8_t>(data + i, i);
            values.push_back(registry::Value::integer(width == 4 ? 100 * (i + 1) : i));
        }
        base_balance.fields[field] = registry::Value::of_list(std::move(values));
    }
    mem<int32_t>(BALANCE_AT + 0x1b8, ALTARS_AT - (BALANCE_AT + 0x1b8));
    mem<uint32_t>(BALANCE_AT + 0x1bc, 8);
    in.base.registries["balance"] = {base_balance};
    // Reload replaces content of mods known at the start; adding a previously unknown mod correctly needs a restart.
    for (const char* mod : {"old", "new"}) {
        registry::ModInput input;
        input.id = mod, input.generation = std::string(mod) == "new" ? 1 : 0;
        in.mods.push_back(std::move(input));
    }
    in.result = registry::compose(*schema, in.base, {}, in.mods);
    in.report = [](const registry::Result& r, bool) { g_last_report = r, ++g_reports; };
    registry_live_install(std::move(in));
    registry_live_world_begin();
    apply_registry_files({});  // the first pack application consumes the staged result; later calls are reloads
}
int balance_notifications = 0, balance_lookups = 0;
KilnProgressionInternalApi balance_notify_table = {
    {sizeof(KilnProgressionInternalApi), KILN_PROGRESSION_INTERNAL_VERSION}, [] { ++balance_notifications; }};
const void* balance_service(KilnStr name, uint32_t version) {
    if (std::string_view(name.ptr, name.len) != KILN_PROGRESSION_INTERNAL_SERVICE) return nullptr;
    ++balance_lookups;
    return version == KILN_PROGRESSION_INTERNAL_VERSION ? &balance_notify_table : nullptr;
}
void balance_progression_notification() {
    balance_fresh();
    KilnApi api{}; api.service = &balance_service;
    const auto* previous = g_api;
    struct Restore { const KilnApi* previous; ~Restore() { g_api = previous; } } restore{previous};
    g_api = &api;
    balance_notifications = balance_lookups = 0;
    RegistryLiveReply reply;
    const auto cap = begin_change(71, "old", balance_edit("levelCap", "60"));
    registry_live_commit(71, cap, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && balance_notifications == 1, "changed level cap notifies progression once");
    const auto points = begin_change(72, "old", balance_edit("skillPointsPerLevel", "5"));
    registry_live_commit(72, points, &reply);
    check(balance_notifications == 2, "changed per-level points notify once");
    const auto same = begin_change(73, "old", balance_edit("skillPointsPerLevel", "5"));
    registry_live_commit(73, same, &reply);
    check(balance_notifications == 2 && balance_lookups == 2, "identical values do no notification or service lookup work");
    registry_live_revert(73, same, &reply);
    check(balance_notifications == 2, "removing an identical layer does no work");
    const auto other = begin_change(74, "old", balance_edit("fogResistance.base", "20"));
    registry_live_commit(74, other, &reply);
    registry_live_revert(74, other, &reply);
    check(balance_notifications == 2, "other balance rows do not notify progression");
    registry_live_revert(72, points, &reply);
    check(balance_notifications == 3, "per-level revert notifies");
    registry_live_revert(71, cap, &reply);
    check(balance_notifications == 4, "cap revert notifies");
    // The sync owner's writes/removal take this same store flush, without the registry's additional bookkeeping seam.
    auto& B = g_gd_sections[KILN_GD_BALANCE];
    for (const auto& [path, value] : {std::pair{"playerLevelCap", 50u}, std::pair{"skillPointsPerLevel", 3u}}) {
        const auto& slot = B.slots.at({BALANCE_ID, path});
        store_put(99, 1000, slot.kind, slot.id, slot.field, -1, slot.addr, 4, reinterpret_cast<const uint8_t*>(&value), "server sync");
    }
    store_flush(nullptr);
    check(balance_notifications == 5, "one complete two-field flush notifies once");
    store_flush(nullptr);
    check(balance_notifications == 5, "empty flush does no work");
    store_drop_owner(99); store_flush(nullptr);
    check(balance_notifications == 6, "sync owner removal notifies once");
    // A failed physical write is not an effective change.
    const auto& s = B.slots.at({BALANCE_ID, "playerLevelCap"});
    uint32_t value = 55;
    g_fail_addrs.insert(s.addr);
    store_put(99, 1001, s.kind, s.id, s.field, -1, s.addr, 4, reinterpret_cast<const uint8_t*>(&value), "server sync");
    store_flush(nullptr);
    check(balance_notifications == 6, "failed write does not notify");
    g_fail_addrs.clear(); store_drop_owner(99); store_flush(nullptr);
    balance_notify_table.header.version++;
    check(!kiln::progression::notify_balance_changed(&api), "wrong internal version is refused");
    balance_notify_table.header.version--;
    balance_notify_table.header.size = sizeof(KilnServiceHeader);
    check(!kiln::progression::notify_balance_changed(&api), "short internal table is refused");
    balance_notify_table.header.size = sizeof(KilnProgressionInternalApi);
    check(!kiln::progression::notify_balance_changed(nullptr), "absent internal provider is safe");
}

// live-balance 4b: every row the game's XP requirement reads (and the cap) notifies too, once per complete batch.
void balance_progression_notification_xp_rows() {
    balance_fresh();
    KilnApi api{}; api.service = &balance_service;
    const auto* previous = g_api;
    struct Restore { const KilnApi* previous; ~Restore() { g_api = previous; } } restore{previous};
    g_api = &api;
    balance_notifications = balance_lookups = 0;
    RegistryLiveReply reply;
    int n = 0;
    for (const char* field : {"xpCurve.start", "xpCurve.end", "xpCurve.levelMax", "xpCurve.seed", "xpCurve.fromKnowledge"}) {
        const auto h = begin_change(75, "old", balance_edit(field, "33"));
        registry_live_commit(75, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && balance_notifications == ++n, std::string(field) + " notifies once");
        registry_live_revert(75, h, &reply);
        check(balance_notifications == ++n, std::string(field) + "'s restoration notifies once");
    }
    for (int i = 0; i < 5; ++i) {
        const std::string field = "xpPerLevel[" + std::to_string(i) + "]";
        const auto h = begin_change(76, "old", balance_edit(field, "4321"));
        registry_live_commit(76, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && balance_notifications == ++n, field + " notifies once: " + reply.reason);
        registry_live_revert(76, h, &reply);
        check(balance_notifications == ++n, field + "'s restoration notifies once");
    }
    const auto same = begin_change(77, "old", balance_edit("xpCurve.seed", "10"));  // the value it has
    registry_live_commit(77, same, &reply);
    registry_live_revert(77, same, &reply);
    check(balance_notifications == n, "an identical XP value does no work");
    const auto many = begin_change(78, "old", "[{" + balance + R"("field":"xpCurve.seed","op":9},{)" + balance +
                                                  R"("field":"xpPerLevel[1]","op":999},{)" + balance + R"("field":"levelCap","op":61}])");
    registry_live_commit(78, many, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && balance_notifications == ++n, "a batch of XP rows and the cap notifies once");
    registry_live_revert(78, many, &reply);
    check(balance_notifications == ++n, "its restoration notifies once");
    for (const char* other : {"fogResistance.base", "durability.start", "unlockCost.seed"}) {
        const auto h = begin_change(79, "old", balance_edit(other, "21"));
        registry_live_commit(79, h, &reply);
        registry_live_revert(79, h, &reply);
    }
    check(balance_notifications == n, "rows the requirement and the cap do not read never notify");
}

// live-balance 4c: the seven durability rows notify kiln.items (kiln.internal.items v1), once per complete batch, restoration
// and sync included; identical values, failed writes and every other row never do. Progression is not told about them.
int items_notifications = 0, items_lookups = 0;
KilnItemsInternalApi items_notify_table = {{sizeof(KilnItemsInternalApi), KILN_ITEMS_INTERNAL_VERSION}, [] { ++items_notifications; }};
const void* balance_and_items_service(KilnStr name, uint32_t version) {
    if (std::string_view(name.ptr, name.len) == KILN_ITEMS_INTERNAL_SERVICE) {
        ++items_lookups;
        return version == KILN_ITEMS_INTERNAL_VERSION ? &items_notify_table : nullptr;
    }
    return balance_service(name, version);
}
void balance_items_notification_durability_rows() {
    balance_fresh();
    KilnApi api{}; api.service = &balance_and_items_service;
    const auto* previous = g_api;
    struct Restore { const KilnApi* previous; ~Restore() { g_api = previous; } } restore{previous};
    g_api = &api;
    balance_notifications = balance_lookups = items_notifications = items_lookups = 0;
    RegistryLiveReply reply;
    int n = 0;
    const char* rows[] = {"durability.start", "durability.growth", "rarityDurability.common", "rarityDurability.uncommon",
                          "rarityDurability.rare", "rarityDurability.epic", "rarityDurability.legendary"};
    for (const char* field : rows) {
        const auto h = begin_change(81, "old", balance_edit(field, "2.5"));
        registry_live_commit(81, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && items_notifications == ++n, std::string(field) + " notifies kiln.items once: " + reply.reason);
        registry_live_revert(81, h, &reply);
        check(items_notifications == ++n, std::string(field) + "'s restoration notifies kiln.items once");
    }
    check(balance_notifications == 0 && balance_lookups == 0, "durability rows never notify kiln.progression");
    const auto same = begin_change(82, "old", balance_edit("rarityDurability.rare", "1"));  // the value it has
    registry_live_commit(82, same, &reply);
    registry_live_revert(82, same, &reply);
    check(items_notifications == n && items_lookups == n, "an identical durability value does no notification or lookup work");
    std::string all = "[";
    for (const char* field : rows) all += std::string(all.size() > 1 ? "," : "") + "{" + balance + "\"field\":\"" + field + "\",\"op\":3}";
    all += "]";
    const auto batch = begin_change(83, "old", all);
    registry_live_commit(83, batch, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && items_notifications == ++n, "all seven rows in one batch notify once: " + reply.reason);
    registry_live_revert(83, batch, &reply);
    check(items_notifications == ++n, "the batch's restoration notifies once");
    const auto mixed = begin_change(84, "old", "[{" + balance + R"("field":"durability.growth","op":4},{)" + balance + R"("field":"levelCap","op":61}])");
    registry_live_commit(84, mixed, &reply);
    check(items_notifications == ++n && balance_notifications == 1, "a batch with a durability row and the cap tells each consumer once");
    registry_live_revert(84, mixed, &reply);
    check(items_notifications == ++n && balance_notifications == 2, "and its restoration once each");
    for (const auto& [other, value] : {std::pair{"fogResistance.base", "7"}, std::pair{"socketChance.common", "0.5"}, std::pair{"unlockCost.seed", "7"},
                                       std::pair{"levelCap", "7"}, std::pair{"xpCurve.seed", "7"}, std::pair{"skillPointsPerLevel", "7"}}) {
        const auto h = begin_change(85, "old", balance_edit(other, value));
        registry_live_commit(85, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied, std::string(other) + " applies: " + reply.reason);
        registry_live_revert(85, h, &reply);
    }
    check(items_notifications == n, "rows the maximum-durability getter does not read never notify kiln.items");
    // The sync owner's writes and removal take the same store flush.
    auto& B = g_gd_sections[KILN_GD_BALANCE];
    for (const char* path : {"durabilityStart", "rarityDurabilityMod.epic"}) {
        const auto& slot = B.slots.at({BALANCE_ID, path});
        const float value = 4.5f;
        store_put(99, 1000, slot.kind, slot.id, slot.field, -1, slot.addr, 4, reinterpret_cast<const uint8_t*>(&value), "server sync");
    }
    store_flush(nullptr);
    check(items_notifications == ++n, "one two-leaf sync flush notifies once");
    store_flush(nullptr);
    check(items_notifications == n, "an empty flush does no work");
    store_drop_owner(99); store_flush(nullptr);
    check(items_notifications == ++n, "the sync owner's removal notifies once");
    const auto& s = B.slots.at({BALANCE_ID, "durabilityGrowth"});
    const float value = 9.5f;
    g_fail_addrs.insert(s.addr);
    store_put(99, 1001, s.kind, s.id, s.field, -1, s.addr, 4, reinterpret_cast<const uint8_t*>(&value), "server sync");
    store_flush(nullptr);
    check(items_notifications == n, "a failed write does not notify");
    g_fail_addrs.clear(); store_drop_owner(99); store_flush(nullptr);
    // kiln-items' table: only this build's, complete; absent is a no-op
    items_notify_table.header.version++;
    check(!kitems::internal::notify_balance_changed(&api), "a wrong kiln.internal.items version is refused");
    items_notify_table.header.version--;
    items_notify_table.header.size = sizeof(KilnServiceHeader);
    check(!kitems::internal::notify_balance_changed(&api), "a short kiln.internal.items table is refused");
    items_notify_table.header.size = sizeof(KilnItemsInternalApi);
    KilnApi without{}; without.service = &balance_service;
    g_api = &without;
    const auto absent = begin_change(86, "old", balance_edit("durability.start", "6"));
    registry_live_commit(86, absent, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied, "without kiln-items' table the change still applies: " + reply.reason);
    registry_live_revert(86, absent, &reply);
    check(items_notifications == n, "and nothing is called");
}

// live-balance 4d: the balance revision content sync reads each step (kiln.internal.registry v5 balance_revision) moves once per
// store batch that changed any balance leaf, restoration, owner removal and sync included, whatever row it is (not only the rows
// kiln.progression or kiln.items read); identical values, failed writes, empty flushes and other sections never move it.
void balance_revision_moves_once_per_effective_balance_batch() {
    balance_fresh();
    KilnApi api{}; api.service = &balance_and_items_service;
    const auto* previous = g_api;
    struct Restore { const KilnApi* previous; ~Restore() { g_api = previous; } } restore{previous};
    g_api = &api;
    RegistryLiveReply reply;
    uint64_t r = store_balance_revision();
    for (const auto& leaf : balance_scalars) {
        // a value inside every row's bounds (socket chances: 0..1)
        const auto h = begin_change(91, "old", balance_edit(leaf.field, leaf.floating ? "0.5" : "7"));
        registry_live_commit(91, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && store_balance_revision() == ++r,
              std::string(leaf.field) + " moves the balance revision once: " + reply.reason);
        registry_live_revert(91, h, &reply);
        check(store_balance_revision() == ++r, std::string(leaf.field) + "'s restoration moves it once");
    }
    const auto same = begin_change(92, "old", balance_edit("rarityDurability.rare", "1"));  // the value it has
    registry_live_commit(92, same, &reply);
    registry_live_revert(92, same, &reply);
    check(store_balance_revision() == r, "an identical value does not move it");
    const auto batch = begin_change(93, "old", "[{" + balance + R"("field":"socketChance.epic","op":3},{)" + balance +
                                                   R"("field":"fogResistance.base","op":4},{)" + balance + R"("field":"levelCap","op":61}])");
    registry_live_commit(93, batch, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && store_balance_revision() == ++r, "a three-row batch moves it once: " + reply.reason);
    registry_live_revert(93, batch, &reply);
    check(store_balance_revision() == ++r, "its restoration once");
    // the sync owner's writes and removal take the same store flush
    auto& B = g_gd_sections[KILN_GD_BALANCE];
    for (const char* path : {"durabilityStart", "rarityDurabilityMod.epic"}) {
        const auto& slot = B.slots.at({BALANCE_ID, path});
        const float value = 4.5f;
        store_put(99, 1000, slot.kind, slot.id, slot.field, -1, slot.addr, 4, reinterpret_cast<const uint8_t*>(&value), "server sync");
    }
    store_flush(nullptr);
    check(store_balance_revision() == ++r, "one two-leaf sync flush moves it once");
    store_flush(nullptr);
    check(store_balance_revision() == r, "an empty flush does not");
    store_drop_owner(99); store_flush(nullptr);
    check(store_balance_revision() == ++r, "the sync owner's removal moves it once");
    const auto& s = B.slots.at({BALANCE_ID, "durabilityGrowth"});
    const float value = 9.5f;
    g_fail_addrs.insert(s.addr);
    store_put(99, 1001, s.kind, s.id, s.field, -1, s.addr, 4, reinterpret_cast<const uint8_t*>(&value), "server sync");
    store_flush(nullptr);
    check(store_balance_revision() == r, "a failed write does not move it");
    g_fail_addrs.clear(); store_drop_owner(99); store_flush(nullptr);
    // another gamedata section's change never does
    gd_fresh();
    r = store_balance_revision();
    const auto other = begin_change(94, "a", "[{" + buff + R"("field":"duration","op":{"mul":2}}])");
    registry_live_commit(94, other, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && store_balance_revision() == r, "a buff change does not move it: " + reply.reason);
    registry_live_revert(94, other, &reply);
    check(store_balance_revision() == r, "nor its restoration");
}

void balance_all_scalar_rows_read_write_revert() {
    for (const auto& leaf : balance_scalars) {
        balance_fresh();
        const auto original = balance_bytes();
        check(num(read("balance", "game:balance", leaf.field)) == (leaf.floating ? 1 : 10), std::string(leaf.field) + " reads the resident scalar");
        RegistryLiveReply reply;
        const auto h = begin_change(71, "old", balance_edit(leaf.field, leaf.floating ? "0.5" : "20"));
        registry_live_commit(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied &&
                  (leaf.floating ? at<float>(BALANCE_AT + leaf.offset) == 0.5f : at<uint32_t>(BALANCE_AT + leaf.offset) == 20),
              std::string(leaf.field) + " writes its scalar: " + reply.reason);
        registry_live_revert(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Reverted && balance_bytes() == original, std::string(leaf.field) + " restores every table byte");
    }
}
void balance_scalar_set_add_mul() {
    for (const auto& [field, offset, floating] : {std::tuple{"durability.start", size_t(0x234), true}, std::tuple{"levelCap", size_t(0x10), false},
                                                std::tuple{"skillPointsPerLevel", size_t(0xb4), false}})
        for (const auto& [op, expected] : {std::pair{"3", 3.0}, {R"({"add":2})", floating ? 3.0 : 12.0}, {R"({"mul":4})", floating ? 4.0 : 40.0}}) {
            balance_fresh();
            const bool byte_scalar = std::string(field) == "skillPointsPerLevel";
            if (byte_scalar) {
                // A synthetic u8 scalar checks the existing scalar binder's reflected width too.
                g_gd_sections[KILN_GD_BALANCE].slots.at({BALANCE_ID, "skillPointsPerLevel"}).f.bytes = 1;
                mem<uint8_t>(BALANCE_AT + offset + 1, 0xa5);
            }
            RegistryLiveReply reply;
            const auto h = begin_change(71, "old", balance_edit(field, op));
            registry_live_commit(71, h, &reply);
            check(reply.outcome == RegistryLiveOutcome::Applied &&
                      (floating ? at<float>(BALANCE_AT + offset) == expected : byte_scalar ? at<uint8_t>(BALANCE_AT + offset) == expected :
                                                                                         at<uint32_t>(BALANCE_AT + offset) == expected),
                  std::string(field) + " set/add/mul: " + reply.reason);
            if (byte_scalar) check(at<uint8_t>(BALANCE_AT + offset + 1) == 0xa5, "a u8 scalar does not overwrite its neighbor");
            registry_live_revert(71, h, &reply);
        }
}
void balance_scalar_storage_bounds() {
    for (const auto& [field, byte_scalar, maximum, too_large] : {
             std::tuple{"durability.start", false, "3.4028234663852886e38", "1e100"},
             std::tuple{"levelCap", false, "4294967295", "4294967296"},
             std::tuple{"skillPointsPerLevel", true, "255", "256"}}) {
        balance_fresh(true);  // exercise storage bounds independently of the schema's tighter gameplay ranges
        if (byte_scalar) g_gd_sections[KILN_GD_BALANCE].slots.at({BALANCE_ID, "skillPointsPerLevel"}).f.bytes = 1;
        const auto original = balance_bytes();
        RegistryLiveReply reply;
        const auto valid = begin_change(71, "old", balance_edit(field, maximum));
        registry_live_commit(71, valid, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied, std::string(field) + " accepts its physical maximum: " + reply.reason);
        registry_live_revert(71, valid, &reply);
        check(balance_bytes() == original, std::string(field) + " maximum reverts exactly");
        for (const std::string& op : {std::string(too_large), std::string("-") + too_large,
                                      std::string("{\"add\":") + too_large + "}", std::string("{\"mul\":") + too_large + "}"}) {
            const auto invalid = begin_change(72, "bad", balance_edit(field, op));
            registry_live_commit(72, invalid, &reply);
            check(reply.outcome == RegistryLiveOutcome::Refused && balance_bytes() == original,
                  std::string(field) + " refuses physical overflow without writing or clamping: " + reply.reason);
            registry_live_revert(72, invalid, &reply);
        }
    }
}
void balance_scalar_lists_and_export_paths() {
    balance_fresh();
    const auto original = balance_bytes();
    RegistryLiveReply reply;
    const auto h = begin_change(71, "old", "[{" + balance + R"("field":"xpPerLevel[2]","op":1234},{)" + balance +
                                          R"("field":"altarsPerFlameLevel[3]","op":200}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<uint32_t>(BALANCE_AT + 0x1e0) == 1234 && at<uint8_t>(ALTARS_AT + 3) == 200,
          "both scalar list element widths are written by index: " + reply.reason);
    check(read("balance", "game:balance", "xpPerLevel") == "[100,200,1234,400,500]" &&
              read("balance", "game:balance", "altarsPerFlameLevel[3]") == "200", "the decoded scalar lists read live");
    check(at<int32_t>(BALANCE_AT + 0x1b8) == ALTARS_AT - (BALANCE_AT + 0x1b8) && at<uint32_t>(BALANCE_AT + 0x1bc) == 8,
          "the blob header and length stay unchanged");
    check(!store_has(A(BALANCE_AT + 0x1b8)) && !store_has(A(BALANCE_AT + 0x1bc)), "no header slot was created");
    for (const auto& [at, path] : {std::pair{BALANCE_AT + 0x1e0, "experienceNeedPerLevel[2]"}, std::pair{ALTARS_AT + 3, "altarsPerFlameLevel[3]"}}) {
        Slot s;
        check(store_slot_copy(A(at), &s) && s.kind == GD_BALANCE && s.id == BALANCE_ID && s.field >= 0 && s.sub == -1 &&
                  g_gd_slot_paths[A(at)] == path, std::string("per-leaf export metadata: ") + path);
    }
    registry_live_revert(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Reverted && balance_bytes() == original, "revert restores the table and list bytes");
}
void balance_generation_bands_and_removal() {
    balance_fresh();
    const auto original = balance_bytes();
    RegistryLiveReply reply;
    const auto high = begin_change(72, "new", "[{" + balance + R"("field":"levelCap","op":90},{)" + balance + R"("field":"xpPerLevel[1]","op":{"mul":2}}])");
    registry_live_commit(72, high, &reply);
    const auto low = begin_change(71, "old", "[{" + balance + R"("field":"levelCap","op":20},{)" + balance + R"("field":"xpPerLevel[1]","op":{"add":10}}])");
    registry_live_commit(71, low, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<uint32_t>(BALANCE_AT + 0x10) == 90 && at<uint32_t>(BALANCE_AT + 0x1dc) == 420,
          "the higher generation wins even when the older mod writes later: " + reply.reason);
    Slot s;
    check(store_slot_copy(A(BALANCE_AT + 0x1dc), &s) && s.layers.size() == 2 && is_registry_seq(s.layers[0].seq) && is_stack_seq(s.layers[1].seq),
          "the scalar element has one evaluated layer in each band");
    registry_live_revert(72, high, &reply);
    check(at<uint32_t>(BALANCE_AT + 0x10) == 20 && at<uint32_t>(BALANCE_AT + 0x1dc) == 210, "removing the higher band restores the lower band");
    registry_live_owner_gone(71);
    registry_live_publish();
    check(balance_bytes() == original, "owner removal restores the resident table's original bytes");
}
void balance_foreign_writer_is_kept_and_reported() {
    balance_fresh();
    RegistryLiveReply reply;
    const auto h = begin_change(71, "old", "[{" + balance + R"("field":"levelCap","op":20},{)" + balance + R"("field":"xpPerLevel[2]","op":1234}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied, "the registry writes before the foreign writer");
    mem<uint32_t>(BALANCE_AT + 0x10, 77), mem<uint32_t>(BALANCE_AT + 0x1e0, 7777);
    registry_live_revert(71, h, &reply);
    registry_live_publish();
    check(at<uint32_t>(BALANCE_AT + 0x10) == 77 && at<uint32_t>(BALANCE_AT + 0x1e0) == 7777, "compare-before-write keeps the foreign scalar and list bytes");
    check(reported("balance[game:balance].levelCap was written by another writer") && reported("balance[game:balance].xpPerLevel was written by another writer"),
          "the foreign writes are reported in Kiln field names");
}
void balance_scalar_list_bounds() {
    for (const auto& [field, at, wide, maximum] : {std::tuple{"xpPerLevel[0]", BALANCE_AT + 0x1d8, true, "4294967295"},
                                                 std::tuple{"altarsPerFlameLevel[0]", ALTARS_AT, false, "255"}}) {
        balance_fresh();
        RegistryLiveReply reply;
        const auto h = begin_change(71, "old", balance_edit(field, maximum));
        registry_live_commit(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && (wide ? ::at<uint32_t>(at) == UINT32_MAX : ::at<uint8_t>(at) == 255),
              std::string(field) + " accepts the exact upper bound: " + reply.reason);
        registry_live_revert(71, h, &reply);
        const auto zero = begin_change(71, "old", balance_edit(field, "0"));
        registry_live_commit(71, zero, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && (wide ? ::at<uint32_t>(at) == 0 : ::at<uint8_t>(at) == 0),
              std::string(field) + " accepts zero: " + reply.reason);
        registry_live_revert(71, zero, &reply);
        for (const std::string& op : {std::string("-1"), std::string(wide ? "4294967296" : "256"), std::string(R"({"add":4294967296})")}) {
            const auto original = balance_bytes();
            const auto bad = begin_change(72, "bad", balance_edit(field, op));
            registry_live_commit(72, bad, &reply);
            check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("storage") != std::string::npos && balance_bytes() == original,
                  std::string(field) + " refuses out-of-range values, never clamps: " + reply.reason);
            registry_live_revert(72, bad, &reply);
        }
        const auto original = balance_bytes();
        const auto huge = begin_change(72, "bad", balance_edit(field, R"({"add":1e100})"));
        registry_live_commit(72, huge, &reply);
        check(reply.outcome == RegistryLiveOutcome::Refused && balance_bytes() == original,
              std::string(field) + " refuses arithmetic beyond even int64, never silently keeps the old value: " + reply.reason);
        registry_live_revert(72, huge, &reply);
    }
}
// review-lbsync: composition can succeed over a different base from the resident scalar list. The int32 merge's
// checked evaluation must reach these projected element rows too, with the failing writer named in the report.
void balance_scalar_list_live_overflow_is_refused() {
    for (const auto& [field, offset, wide] : {std::tuple{"xpPerLevel", BALANCE_AT + 0x1d8, true},
                                            std::tuple{"altarsPerFlameLevel", ALTARS_AT, false}}) {
        for (const auto& [mul, text] : std::vector<std::pair<const char*, const char*>>{
                 {"1e18", "more than a whole-number field holds"}, {"1e308", "not a finite number"}}) {
            balance_fresh();
            g.in->base.registries["balance"][0].fields.at(field).list[0] = registry::Value::integer(0);
            if (wide) mem<uint32_t>(offset, 10); else mem<uint8_t>(offset, 10);
            const auto original = balance_bytes();
            const auto op = std::string(R"({"mul":)") + mul + R"(,"add":1})";
            RegistryLiveReply reply;
            const auto h = begin_change(71, "old", "[{" + balance + R"("field":"levelCap","op":20},{)" + balance +
                "\"field\":\"" + field + "[0]\",\"op\":" + op + "}]");
            registry_live_commit(71, h, &reply);
            check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find(text) != std::string::npos,
                  std::string(field) + " live overflow refuses the manual transaction: " + reply.reason);
            check(balance_bytes() == original, "an overflowing indexed edit rolls back the other valid field too");
            registry_live_revert(71, h, &reply);
            g_files = {{"old/content/balance.json", std::string(R"({"registry":{"alter":)") +
                balance_edit(std::string(field) + "[0]", op) + "}}"}};
            apply_registry_files(files_of({{"old", "old/content/balance.json"}}));
            check(g.in->result.refused.empty(), "the indexed edit fits over the composition base");
            const auto refused = std::find_if(g_last_report.refused.begin(), g_last_report.refused.end(), [&](const auto& r) {
                return r.mod == "old" && r.id == "game:balance" && r.field == field && r.reason.find(text) != std::string::npos;
            });
            check(refused != g_last_report.refused.end(), std::string(field) + " live overflow is refused with its writer and reason: " + text);
            check(balance_bytes() == original, "the refused indexed edit leaves every resident byte unchanged");
        }
    }
}
void balance_scalar_list_bad_index_and_length() {
    for (const char* field : {"xpPerLevel", "altarsPerFlameLevel"}) {
        balance_fresh();
        const auto original = balance_bytes();
        RegistryLiveReply reply;
        const auto index = begin_change(71, "old", balance_edit(std::string(field) + "[99]", "42"));
        registry_live_commit(71, index, &reply);
        check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("element 99") != std::string::npos && balance_bytes() == original,
              std::string(field) + " refuses an index past the end: " + reply.reason);
        registry_live_revert(71, index, &reply);
        const auto resize = begin_change(72, "bad", "[{" + balance + "\"field\":\"" + field + R"(","list":"clear"}])");
        registry_live_commit(72, resize, &reply);
        check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("keeps its " + std::string(field)) != std::string::npos &&
                  balance_bytes() == original, std::string(field) + " refuses length changes in the binder: " + reply.reason);
        registry_live_revert(72, resize, &reply);
    }
}
// review-bal: the binder's own index check. The base the stage composes over can hold a longer list than the resident table
// (an asset override newer than the table the world keeps): an index past the live end is refused, never matched to nothing.
void balance_scalar_list_index_past_the_resident_end() {
    for (const auto& [field, path] : {std::pair{"xpPerLevel", "experienceNeedPerLevel"}, std::pair{"altarsPerFlameLevel", "altarsPerFlameLevel"}}) {
        balance_fresh();
        g_gd_sections[KILN_GD_BALANCE].lists.at({BALANCE_ID, path}) = 3;  // the composed base keeps its longer list
        const auto original = balance_bytes();
        RegistryLiveReply reply;
        const auto h = begin_change(71, "old", balance_edit(std::string(field) + "[4]", "42"));
        registry_live_commit(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("no element 4 here (it has 3)") != std::string::npos &&
                  balance_bytes() == original,
              std::string(field) + " refuses an index the base has and the resident list has not: " + reply.reason);
        registry_live_revert(71, h, &reply);
    }
}
void balance_manual_rollback_and_reload() {
    balance_fresh();
    const auto original = balance_bytes();
    RegistryLiveReply reply;
    const auto bad = begin_change(71, "old", "[{" + balance + R"("field":"levelCap","op":20},{)" + balance + R"("field":"altarsPerFlameLevel[0]","op":256}])");
    registry_live_commit(71, bad, &reply);
    check(reply.outcome == RegistryLiveOutcome::Refused && balance_bytes() == original, "a Manual refusal rolls back the other valid scalar too");
    registry_live_revert(71, bad, &reply);
    // A prior boot patch is the live original, and an older pack below the registry is the relative op's base.
    mem<uint32_t>(BALANCE_AT + 0x1d8, 321);
    uint8_t bytes[4]; const uint32_t packed = 400; std::memcpy(bytes, &packed, 4);
    store_put(PACK, kPackSeq, GD_BALANCE, BALANCE_ID, 126, -1, A(BALANCE_AT + 0x1d8), 4, bytes, "older balance pack");
    store_flush(nullptr);
    g_files = {{"old/content/balance.json", R"({"registry":{"alter":[{"registry":"balance","select":"game:balance","field":"xpPerLevel[0]","op":{"add":10}}]}})"}};
    const auto files = files_of({{"old", "old/content/balance.json"}});
    apply_registry_files(files);
    check(at<uint32_t>(BALANCE_AT + 0x1d8) == 410, "the indexed edit evaluates over the older pack");
    g_files["old/content/balance.json"] = R"({"registry":{"alter":[{"registry":"balance","select":"game:balance","field":"xpPerLevel[0]","op":{"mul":2}}]}})";
    apply_registry_files(files);
    check(at<uint32_t>(BALANCE_AT + 0x1d8) == 800, "a changed pack reloads over the value below the band");
    g_files["old/content/balance.json"] = "{}";
    apply_registry_files(files);
    check(at<uint32_t>(BALANCE_AT + 0x1d8) == 400, "removing the registry section restores the older pack");
    store_drop_owner(PACK); store_flush(nullptr);
    check(at<uint32_t>(BALANCE_AT + 0x1d8) == 321, "removing the older pack restores the prior boot-patched original");
    g_files.clear();
}

// reg-abilities 2a: one event list plus the impulse's duration and float vector component.
struct AbilityLeafCase {
    const char* field;
    size_t at;
    bool time;
    double before, written;
};
const AbilityLeafCase ability_leaves[] = {
    {"releases[2].time", SPAWN2, true, 0.9, 0.75},
    {"impulses[1].duration", IMPULSE1 + 8, true, 0.4, 0.5},
    {"impulses[1].upright.y", IMPULSE1 + 32, false, 8.0, 10.0},
};
bool ability_leaf_is(const AbilityLeafCase& leaf, double want) {
    return leaf.time ? at<int64_t>(leaf.at) == std::llround(want * 1e9) : at<float>(leaf.at) == static_cast<float>(want);
}
std::string ability_edit(const char* field, const std::string& op) {
    return "[{" + cast + "\"field\":\"" + field + "\",\"op\":" + op + "}]";
}
// abil-range (owner: no arbitrary caps): timing.<kind> and length take any duration the game's keen::Time holds, 0 to
// 9223372036 s (signed 64-bit nanoseconds in whole seconds; was 600): above 600 s is written, reads back and reverts, set and
// relative (the eventTime binder's own range check over the value below); the top value converts without overflow; a negative
// time and one past the top are refused and write nothing.
void ability_timing_and_length_take_any_game_duration() {
    constexpr int64_t kTopNs = 9'223'372'036'000'000'000ll;  // 9223372036 s, below INT64_MAX (9223372036.854775807 s)
    struct Case {
        const char* field;
        const char* op;
        size_t at;
        int64_t ns;
        double reads;
    };
    const Case ok[] = {
        {"timing.release", "3600", SPAWN0, 3'600'000'000'000ll, 3600},
        {"timing.release", "{\"mul\":1000}", SPAWN0, 650'000'000'000ll, 650},
        {"timing.release", "9223372036", SPAWN0, kTopNs, 9223372036.0},
        {"length", "86400", CAST_LENGTH, 86'400'000'000'000ll, 86400},
        {"length", "{\"add\":3600}", CAST_LENGTH, 3'602'083'000'000ll, 3602.083},
        {"length", "9223372036", CAST_LENGTH, kTopNs, 9223372036.0},
    };
    int n = 90;
    for (const auto& c : ok) {
        gd_fresh();
        const int64_t was = at<int64_t>(c.at);
        RegistryLiveReply reply;
        const auto h = begin_change(n, "a", ability_edit(c.field, c.op));
        registry_live_commit(n, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(c.at) == c.ns,
              std::string(c.field) + " " + c.op + " is written in the game's nanoseconds: " + reply.reason);
        if (c.at == SPAWN0) check(at<int64_t>(SPAWN1) == c.ns && at<int64_t>(SPAWN2) == 900'000'000ll, "the moment moves whole, a later spawn stays");
        check(num(read("abilities", "game:fire_cast", c.field)) == c.reads, std::string(c.field) + " reads back: " + read("abilities", "game:fire_cast", c.field));
        registry_live_revert(n, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Reverted && at<int64_t>(c.at) == was, std::string(c.field) + " " + c.op + " reverts");
        ++n;
    }
    const std::pair<const char*, const char*> refused[] = {
        {"timing.release", "-0.5"}, {"length", "-1"}, {"timing.release", "9223372037"}, {"length", "9223372037"}, {"length", "{\"mul\":1e10}"},
    };
    for (const auto& [field, op] : refused) {
        gd_fresh();
        uint64_t h = 0;
        RegistryLiveReply sub, reply;
        check(registry_live_begin(n, "b", 4, &h) == KILN_OK, "begin");
        registry_live_submit(n, h, doc_of("b", ability_edit(field, op)), &sub, nullptr);
        registry_live_commit(n, h, &reply);
        check((sub.accepted == 0 || reply.outcome == RegistryLiveOutcome::Refused) && at<int64_t>(SPAWN0) == 650'000'000ll &&
                  at<int64_t>(SPAWN1) == 650'000'000ll && at<int64_t>(CAST_LENGTH) == 2'083'000'000ll,
              std::string(field) + " " + op + " is refused and writes nothing: " + reply.reason);
        registry_live_revert(n, h, &reply);
        ++n;
    }
}

void ability_list_leaf_write_read_revert() {
    for (const auto& leaf : ability_leaves) {
        gd_fresh();
        check(std::abs(num(read("abilities", "game:fire_cast", leaf.field)) - leaf.before) < 1e-8, std::string(leaf.field) + " reads its own event: " + read("abilities", "game:fire_cast", leaf.field));
        RegistryLiveReply reply;
        const int before = g_written;
        const auto h = begin_change(71, "a", ability_edit(leaf.field, std::to_string(leaf.written)));
        registry_live_commit(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && ability_leaf_is(leaf, leaf.written), std::string(leaf.field) + " writes: " + reply.reason);
        check(std::abs(num(read("abilities", "game:fire_cast", leaf.field)) - leaf.written) < 1e-8, std::string(leaf.field) + " reads back");
        check(at<int64_t>(SPAWN0) == 650'000'000ll && at<int64_t>(IMPULSE0 + 8) == 200'000'000ll && at<float>(IMPULSE0 + 32) == 5,
              "the earlier events keep their values");
        check(g_written > before, "gamedata is told after the write (time writes keep events sorted)");
        registry_live_revert(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Reverted && ability_leaf_is(leaf, leaf.before), std::string(leaf.field) + " reverts");
        check(std::abs(num(read("abilities", "game:fire_cast", leaf.field)) - leaf.before) < 1e-8, std::string(leaf.field) + " reads the reverted value");
    }
}
void ability_list_leaf_relative_add() {
    for (const auto& leaf : ability_leaves) {
        gd_fresh();
        RegistryLiveReply reply;
        const auto h = begin_change(71, "a", ability_edit(leaf.field, R"({"add":0.125})"));
        registry_live_commit(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && ability_leaf_is(leaf, leaf.before + 0.125), std::string(leaf.field) + " adds over its live value: " + reply.reason);
        registry_live_revert(71, h, &reply);
        check(ability_leaf_is(leaf, leaf.before), "relative add reverts");
    }
}
void ability_list_leaf_foreign_live_write() {
    for (const auto& leaf : ability_leaves) {
        gd_fresh();
        RegistryLiveReply reply;
        const auto first = begin_change(71, "a", ability_edit(leaf.field, std::to_string(leaf.written)));
        registry_live_commit(71, first, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied, "the first mod writes: " + reply.reason);
        const auto second = begin_change(72, "b", ability_edit(leaf.field, R"({"add":0.125})"));
        registry_live_commit(72, second, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && ability_leaf_is(leaf, leaf.written + 0.125), "another mod's live add composes on the same slot: " + reply.reason);
        registry_live_revert(71, first, &reply);
        check(ability_leaf_is(leaf, leaf.before + 0.125), "removing the first mod keeps the foreign live add");
        registry_live_revert(72, second, &reply);
        check(ability_leaf_is(leaf, leaf.before), "removing the foreign mod restores the game");
    }
}
void ability_list_length_changes_refused() {
    for (const char* list : {"releases", "impulses"}) {
        gd_fresh();
        RegistryLiveReply reply;
        const auto h = begin_change(71, "a", "[{" + cast + "\"field\":\"" + list + R"(","list":"clear"}])");
        registry_live_commit(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("keeps its " + std::string(list)) != std::string::npos,
              std::string(list) + " refuses a different length: " + reply.reason);
        check(at<int64_t>(SPAWN2) == 900'000'000ll && at<int64_t>(IMPULSE1 + 8) == 400'000'000ll && at<float>(IMPULSE1 + 32) == 8,
              "a refused length change writes nothing");
    }
}

// ---- attr-gear R4: a release's chance, counts, consume and skill references (abilities 0.1.4) ----
std::array<uint8_t, 16> ref_at(size_t addr) {
    std::array<uint8_t, 16> b{};
    for (size_t k = 0; k < 16; ++k) b[k] = at<uint8_t>(addr + k);
    return b;
}
bool ref_is(size_t addr, const uint8_t want[16]) {
    const auto b = ref_at(addr);
    return std::memcmp(b.data(), want, 16) == 0;
}
const uint8_t ZERO16[16] = {};
std::string rel_read(size_t i, const char* leaf) { return read("abilities", "game:fire_cast", "releases[" + std::to_string(i) + "]." + leaf); }
void release_members_read() {
    gd_fresh();
    check(rel_read(0, "chance") == "1.0" && rel_read(1, "chance") == "0.5" && rel_read(2, "chance") == "0.25", "chance reads the event's: " + rel_read(0, "chance"));
    check(rel_read(1, "count.min") == "1" && rel_read(1, "count.max") == "2" && rel_read(2, "count.min") == "0", "the counts read the event's bytes: " + rel_read(1, "count.max"));
    check(rel_read(0, "consume") == "true" && rel_read(1, "consume") == "false", "consume reads the event's bool");
    check(rel_read(1, "skill") == "\"game:skill_4475e8dd\"", "a skill reference reads as the node's Kiln id, by the FNV-1a of its 16 bytes: " + rel_read(1, "skill"));
    check(rel_read(0, "skill") == "null" && rel_read(1, "forbiddenSkill") == "null", "the zero reference reads null");
    const std::string whole = read("abilities", "game:fire_cast", "releases");
    check(whole.find("\"skill\":\"game:skill_4475e8dd\"") != std::string::npos && whole.find("\"count.max\":2") != std::string::npos,
          "the whole list reads every member: " + whole);
}
void release_members_write_read_revert() {
    gd_fresh();
    RegistryLiveReply reply;
    const auto h = begin_change(71, "a", "[{" + cast + R"("field":"releases[1].chance","op":1},{)" + cast + R"("field":"releases[1].count.max","op":{"add":1}},{)" +
                                             cast + R"("field":"releases[0].consume","op":false},{)" + cast + R"("field":"releases[1].skill","op":{"set":null}},{)" + cast +
                                             R"("field":"releases[2].forbiddenSkill","op":"game:skill_8efcc472"},{)" + cast +
                                             R"("field":"releases[2].skill","op":"game:skill_g7"}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied, "the release members write: " + reply.reason);
    check(at<float>(rel_at(1, R_CHANCE)) == 1.0f && at<uint8_t>(rel_at(1, R_MAX)) == 3 && at<uint8_t>(rel_at(0, R_CONSUME)) == 0,
          "chance, a relative count and consume land in the event's own bytes");
    check(ref_is(rel_at(1, R_SKILL), ZERO16), "null writes the zero reference (no condition)");
    const auto forbidden = ref_at(rel_at(2, R_FORBIDDEN));
    check(kc::fnv1a(forbidden.data(), 16) == ROOT_NODE && std::memcmp(forbidden.data(), "kiln.skill.", 11) == 0,
          "a game node (no GUID in the tree) gets Kiln's 16 bytes, whose FNV-1a is its id");
    check(ref_is(rel_at(2, R_SKILL), G7), "a node with a GUID of its own in the id table gets that GUID");
    check(rel_read(1, "chance") == "1.0" && rel_read(1, "count.max") == "3" && rel_read(0, "consume") == "false" && rel_read(1, "skill") == "null" &&
              rel_read(2, "forbiddenSkill") == "\"game:skill_8efcc472\"" && rel_read(2, "skill") == "\"game:skill_g7\"",
          "each reads back by its Kiln value: " + read("abilities", "game:fire_cast", "releases"));
    check(at<uint8_t>(rel_at(1, R_MIN)) == 1 && at<float>(rel_at(0, R_CHANCE)) == 1.0f && at<uint8_t>(rel_at(2, R_CONSUME)) == 1 &&
              ref_is(rel_at(0, R_SKILL), ZERO16) && at<int64_t>(SPAWN1) == 650'000'000ll,
          "the leaves no edit names keep the game's values");
    registry_live_revert(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Reverted && at<float>(rel_at(1, R_CHANCE)) == 0.5f && at<uint8_t>(rel_at(1, R_MAX)) == 2 &&
              at<uint8_t>(rel_at(0, R_CONSUME)) == 1 && ref_is(rel_at(1, R_SKILL), GAME_SKILL_REF) && ref_is(rel_at(2, R_FORBIDDEN), ZERO16) &&
              ref_is(rel_at(2, R_SKILL), ZERO16),
          "everything reverts to the game's bytes, the game's own reference included");
}
// Setting the node a release already names keeps the game's 16 bytes (compare-before-write: nothing to change).
void release_skill_same_node_keeps_the_games_bytes() {
    gd_fresh();
    RegistryLiveReply reply;
    const auto h = begin_change(71, "a", ability_edit("releases[*].skill", R"("game:skill_4475e8dd")"));
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && ref_is(rel_at(1, R_SKILL), GAME_SKILL_REF), "the node it names already: the game's bytes stay: " + reply.reason);
    const auto made = ref_at(rel_at(0, R_SKILL));
    check(kc::fnv1a(made.data(), 16) == SKILL_NODE && ref_at(rel_at(2, R_SKILL)) == made, "the others get the node's reference, the same bytes each");
    registry_live_revert(71, h, &reply);
    check(ref_is(rel_at(0, R_SKILL), ZERO16) && ref_is(rel_at(1, R_SKILL), GAME_SKILL_REF), "reverts");
}
// Refusals in Kiln words, for that entry, nothing written: a node the world's tree does not have (one of the id table, one of
// none), a count past its byte (the schema's range), a fraction for a count, a chance above 1.
void release_member_refusals() {
    const std::pair<std::string, std::string> edits[] = {
        {ability_edit("releases[0].skill", R"("game:skill_gone")"), "is no node of this world's skill tree"},
        {ability_edit("releases[0].forbiddenSkill", R"("game:skill_00000001")"), "is no node of this world's skill tree"},
        {ability_edit("releases[0].count.max", "256"), ""},
        {ability_edit("releases[0].count.min", "1.5"), "not_exact"},
        {ability_edit("releases[0].chance", "1.5"), ""},
    };
    for (const auto& [edit, needle] : edits) {
        gd_fresh();
        RegistryLiveReply reply;
        const auto h = begin_change(71, "a", edit);
        registry_live_commit(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Refused && (needle.empty() || reply.reason.find(needle) != std::string::npos),
              edit + " is refused: " + reply.reason);
        check(reply.reason.find("requiredSkill") == std::string::npos && reply.reason.find("SpawnCount") == std::string::npos, "never the game's member names");
        check(ref_is(rel_at(0, R_SKILL), ZERO16) && ref_is(rel_at(0, R_FORBIDDEN), ZERO16) && at<uint8_t>(rel_at(0, R_MAX)) == 1 &&
                  at<uint8_t>(rel_at(0, R_MIN)) == 1 && at<float>(rel_at(0, R_CHANCE)) == 1.0f,
              "nothing of a refused edit is written");
    }
}
// A whole element or list names only the leaves it holds: the 0.1.3 form of a release ({"time": ...}) keeps its chance, counts,
// consume and skills; a whole element that gives them sets them.
void release_whole_element_keeps_the_members_it_leaves_out() {
    gd_fresh();
    RegistryLiveReply reply;
    auto h = begin_change(71, "a", ability_edit("releases[1]", R"({"set":{"time":0.7}})"));
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(SPAWN1) == 700'000'000ll && at<float>(rel_at(1, R_CHANCE)) == 0.5f &&
              at<uint8_t>(rel_at(1, R_MAX)) == 2 && ref_is(rel_at(1, R_SKILL), GAME_SKILL_REF),
          "a time-only element moves the release and keeps the rest: " + reply.reason);
    registry_live_revert(71, h, &reply);
    gd_fresh();
    h = begin_change(71, "a", ability_edit("releases[1]", R"({"set":{"time":0.65,"chance":1,"count":{"min":2,"max":2},"consume":true,"skill":null,"forbiddenSkill":null}})"));
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<float>(rel_at(1, R_CHANCE)) == 1.0f && at<uint8_t>(rel_at(1, R_MIN)) == 2 &&
              at<uint8_t>(rel_at(1, R_MAX)) == 2 && at<uint8_t>(rel_at(1, R_CONSUME)) == 1 && ref_is(rel_at(1, R_SKILL), ZERO16),
          "a whole element sets every member it gives: " + reply.reason);
    registry_live_revert(71, h, &reply);
    check(ref_is(rel_at(1, R_SKILL), GAME_SKILL_REF) && at<uint8_t>(rel_at(1, R_MIN)) == 1, "and reverts");
}
// Kiln's 16 bytes for a node: their FNV-1a is the node's id, the same bytes every time, none for the id 0 (zero is none).
void release_node_reference_bytes() {
    for (const uint32_t node : {SKILL_NODE, ROOT_NODE, 0xbd804792u, 0xb66eb956u, 1u, 0xffffffffu}) {
        uint8_t a[16] = {}, b[16] = {};
        check(node_ref_bytes(node, a) && node_ref_bytes(node, b) && kc::fnv1a(a, 16) == node && std::memcmp(a, b, 16) == 0 && !zero_bytes(a, 16),
              "a node's reference hashes to its id and is the same each time");
    }
    uint8_t z[16] = {};
    check(!node_ref_bytes(0, z), "the id 0 has no reference");
    // the prototype's (tools: a Python twin of the solver) bytes for the made-up node: the order of the search is fixed
    const uint8_t want[16] = {0x6b, 0x69, 0x6c, 0x6e, 0x2e, 0x73, 0x6b, 0x69, 0x6c, 0x6c, 0x2e, 0x00, 0x24, 0x02, 0xad, 0x38};
    uint8_t got[16] = {};
    check(node_ref_bytes(SKILL_NODE, got) && std::memcmp(got, want, 16) == 0, "the search order is fixed: the same bytes on every build of Kiln");
}
// A build whose release member is not the kind the row says refuses the list as a broken mapping, in Kiln words.
void release_member_mapping_refusal() {
    gd_fresh();
    auto& f = g_gd_sections[KILN_GD_SEQUENCES].slots[{CAST, "subSequences[0].events[keen::actor::SpawnEntityEvent#0].requiredSkill"}].f;
    f.bytes = 4, f.vt = KILN_CV_FLOAT, f.ref = false;
    RegistryLiveReply reply;
    const auto h = begin_change(71, "a", ability_edit("releases[0].chance", "0.5"));
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("not a reference on this game build") != std::string::npos &&
              reply.reason.find("requiredSkill") == std::string::npos,
          "a member that is no reference on this build refuses the list in Kiln words: " + reply.reason);
    check(at<float>(rel_at(0, R_CHANCE)) == 1.0f, "nothing is written");
}

// reg-abilities 2b: flags use the element row's names (fuel is FuelAmount, not Fuel); unknown bits stay as the game has them.
void ability_event_flags_write_read_revert() {
    for (size_t i = 0; i < 2; ++i) {
        gd_fresh();
        const std::string field = "costs[" + std::to_string(i) + "].ignore";
        const std::string original = i ? R"(["mana"])" : R"(["stamina","fuel"])";
        check(read("abilities", "game:fire_cast", field) == original, "flags read the element row's Kiln names: " + read("abilities", "game:fire_cast", field));
        RegistryLiveReply reply;
        const auto h = begin_change(71, "a", ability_edit(field.c_str(), R"(["fuel","specialAbility"])"));
        registry_live_commit(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied && at<uint8_t>(i ? COST_MASK1 : COST_MASK0) == (i ? 0x54 : 0x94), "flags write the named bits and preserve unknown ones: " + reply.reason);
        check(read("abilities", "game:fire_cast", field) == R"(["fuel","specialAbility"])", "flags read back");
        check(at<int32_t>(COST_MANA) == 100, "untouched own cost stays, absent costs do not prevent a mask edit");
        registry_live_revert(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Reverted && at<uint8_t>(i ? COST_MASK1 : COST_MASK0) == (i ? 0x42 : 0x85), "mask reverts");
        check(read("abilities", "game:fire_cast", field) == original, "reverted mask reads back");
    }
}
void ability_event_configs_absent_and_present() {
    gd_fresh();
    check(read("abilities", "game:fire_cast", "costs[1].mana") == "null", "an absent per-event cost reads null: " + read("abilities", "game:fire_cast", "costs[1].mana"));
    check(read("abilities", "game:fire_cast", "buffs[1].duration") == "null", "an absent buff time reads null");
    check(read("abilities", "game:fire_cast", "costs[0].mana") == "100", "another element's own cost reads normally");
    RegistryLiveReply reply;
    const auto h = begin_change(71, "a", "[{" + cast + R"("field":"costs[0].mana","op":{"add":-25}},{)" + cast + R"("field":"buffs[0].duration","op":8}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int32_t>(COST_MANA) == 75 && at<int64_t>(BUFF_EVENT_DURATION) == 8'000'000'000ll, "own costs and buff times write without touching absent leaves: " + reply.reason);
    check(read("abilities", "game:fire_cast", "costs[0].mana") == "75" && std::abs(num(read("abilities", "game:fire_cast", "buffs[0].duration")) - 8) < 1e-8, "configs read back");
    registry_live_revert(71, h, &reply);
    check(at<int32_t>(COST_MANA) == 100 && at<int64_t>(BUFF_EVENT_DURATION) == 5'000'000'000ll, "configs revert");
}
void ability_event_absent_config_edit_refused() {
    for (const char* field : {"costs[1].mana", "costs[*].mana", "buffs[1].duration"}) {
        gd_fresh();
        RegistryLiveReply reply;
        const auto h = begin_change(71, "a", ability_edit(field, "3"));
        registry_live_commit(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("has no value of this field") != std::string::npos,
              std::string(field) + " refuses this entry because an addressed event has no value: " + reply.reason);
        check(reply.reason.find("impactValues") == std::string::npos && reply.reason.find("0xaf236ece") == std::string::npos, "absence is explained in Kiln words");
        check(at<int32_t>(COST_MANA) == 100 && at<int64_t>(BUFF_EVENT_DURATION) == 5'000'000'000ll, "the entry is not written in part");
    }
}
// review-abil: a whole element or a whole list names only the leaves it holds. An event's config it leaves out (as the model
// composes it: the event keeps none) does not refuse it; one it gives a value is still refused for the entry.
void ability_event_whole_element_leaves_absent_configs_out() {
    gd_fresh();
    RegistryLiveReply reply;
    auto h = begin_change(71, "a", "[{" + cast + R"("field":"costs[1]","op":{"set":{"time":0.8,"ignore":["fuel"]}}},{)" + cast +
                                       R"("field":"buffs[1]","op":{"set":{"time":0.5}}}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(PAY1) == 800'000'000ll && at<uint8_t>(COST_MASK1) == 0x44 &&
          at<int64_t>(BUFF_EVENT1) == 500'000'000ll, "whole elements without the events' absent configs are written: " + reply.reason);
    check(read("abilities", "game:fire_cast", "costs[1].mana") == "null" && read("abilities", "game:fire_cast", "buffs[1].duration") == "null",
          "the events still have no configs of their own");
    check(at<int32_t>(COST_MANA) == 100 && at<int64_t>(BUFF_EVENT_DURATION) == 5'000'000'000ll, "the other events keep theirs");
    registry_live_revert(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Reverted && at<int64_t>(PAY1) == 700'000'000ll && at<uint8_t>(COST_MASK1) == 0x42 &&
          at<int64_t>(BUFF_EVENT1) == 600'000'000ll, "the whole elements revert");
    gd_fresh();
    h = begin_change(71, "a", "[{" + cast + R"("field":"buffs","list":{"replace":[{"time":0.45,"duration":6},{"time":0.65}]}}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(BUFF_EVENT0) == 450'000'000ll && at<int64_t>(BUFF_EVENT_DURATION) == 6'000'000'000ll &&
          at<int64_t>(BUFF_EVENT1) == 650'000'000ll, "a whole list without an event's absent config is written: " + reply.reason);
    registry_live_revert(71, h, &reply);
    check(at<int64_t>(BUFF_EVENT0) == 400'000'000ll && at<int64_t>(BUFF_EVENT_DURATION) == 5'000'000'000ll && at<int64_t>(BUFF_EVENT1) == 600'000'000ll,
          "the whole list reverts");
    gd_fresh();
    h = begin_change(71, "a", ability_edit("buffs[1]", R"({"set":{"time":0.5,"duration":3}})"));
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("buffs[1].duration") != std::string::npos &&
          reply.reason.find("has no value of this field") != std::string::npos, "a whole element that gives an absent config a value is refused: " + reply.reason);
    check(at<int64_t>(BUFF_EVENT1) == 600'000'000ll && at<int64_t>(BUFF_EVENT_DURATION) == 5'000'000'000ll, "nothing of it is written");
}
void ability_event_config_not_exact() {
    gd_fresh();
    const std::string path = "subSequences[0].events[keen::actor::ApplyBuffEvent#0].impactValues.0xbee6d4a9";
    auto& f = g_gd_sections[KILN_GD_SEQUENCES].slots[{CAST, path}].f;
    f.bytes = 4, f.vt = KILN_CV_INT, f.is_signed = true;
    mem<int32_t>(BUFF_EVENT_DURATION, 5);
    RegistryLiveReply reply;
    const auto h = begin_change(71, "a", ability_edit("buffs[0].duration", "0.5"));
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("not_exact:") != std::string::npos && reply.reason.find("buffs[0].duration") != std::string::npos,
          "a whole-number config refuses a fraction by the indexed Kiln name: " + reply.reason);
    check(at<int32_t>(BUFF_EVENT_DURATION) == 5, "not_exact leaves the whole value alone");
}
// rel322 (the 0.2.0-dev.32.2 regproof's abilities.costs[].mana): a whole-number cost (schema int) given a fraction is refused with the
// stable not_exact token and a reason, by its leaf and by a whole list as the lab's producer writes it: the submit's result names it
// (Refused, nothing accepted), the commit's verdict too, and nothing is written.
void ability_cost_fraction_refused_by_name() {
    const std::pair<std::string, const char*> edits[] = {
        {ability_edit("costs[0].mana", "100.5"), "abilities.costs[0].mana"},
        {"[{" + cast + R"("field":"costs","op":[{"time":0.65,"ignore":["stamina","fuel"],"mana":100.5},{"time":0.7,"ignore":["mana"]}]}])", "abilities.costs[].mana"},
    };
    for (const auto& [edit, name] : edits) {
        gd_fresh();
        uint64_t h = 0;
        RegistryLiveReply sub, reply;
        std::string report;
        check(registry_live_begin(76, "a", 4, &h) == KILN_OK, "begin");
        check(registry_live_submit(76, h, doc_of("a", edit), &sub, &report) == KILN_OK, "submit");
        const std::string token = std::string(KILN_REGISTRY_LIVE_REASON_NOT_EXACT) + ": ";
        check(sub.accepted == 0 && sub.refused == 1 && sub.outcome == RegistryLiveOutcome::Refused && sub.reason.rfind(token, 0) == 0 &&
                  sub.reason.find(name) != std::string::npos && sub.reason.find("game:fire_cast") != std::string::npos && sub.reason.find("100.5") != std::string::npos,
              std::string("the submit names the fraction's refusal (") + name + "): " + sub.reason + " | " + report);
        registry_live_commit(76, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason == sub.reason, "the commit's verdict is the same refusal: " + reply.reason);
        check(at<int32_t>(COST_MANA) == 100, "the cost is not written");
    }
}
void ability_event_time_claim_excludes_only_that_event() {
    for (size_t index : {0u, 1u, 2u}) {
        gd_fresh();
        RegistryLiveReply reply;
        const std::string field = "releases[" + std::to_string(index) + "].time";
        const auto h = begin_change(71, "a", "[{" + cast + R"("field":"timing.release","op":{"add":-0.15}},{)" + cast + "\"field\":\"" + field + R"(","op":{"add":0.1}}])");
        registry_live_commit(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied, "a moment and one claimed event are accepted: " + reply.reason);
        check(at<int64_t>(SPAWN0) == (index == 0 ? 750'000'000ll : 500'000'000ll) && at<int64_t>(SPAWN1) == (index == 1 ? 750'000'000ll : 500'000'000ll) &&
              at<int64_t>(SPAWN2) == (index == 2 ? 1'000'000'000ll : 900'000'000ll), "only the claimed event is taken out of the first moment; relative list ops use the value below the registry");
        check(std::abs(num(read("abilities", "game:fire_cast", "timing.release")) - 0.5) < 1e-8, "the moment reads its first remaining slot");
        registry_live_revert(71, h, &reply);
        check(at<int64_t>(SPAWN0) == 650'000'000ll && at<int64_t>(SPAWN1) == 650'000'000ll && at<int64_t>(SPAWN2) == 900'000'000ll, "both names revert");
    }
    gd_fresh();
    RegistryLiveReply reply;
    const auto h = begin_change(71, "a", "[{" + cast + R"("field":"timing.release","op":0.5},{)" + cast + R"("field":"releases[0]","op":{"set":{"time":0.8}}}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(SPAWN0) == 800'000'000ll && at<int64_t>(SPAWN1) == 500'000'000ll, "a whole-element edit claims its time too: " + reply.reason);
    registry_live_revert(71, h, &reply);
}
// review-abil (coordinator decision): a moment whose every event a list edit sets stays active and writes nothing, reads null with
// the reason, and applies again when a claim ends (no refusal, no switch-off, no world restart).
void ability_event_time_all_claimed_moment_waits() {
    for (const bool replace : {false, true}) {
        const std::string list_edit = replace ? R"("field":"releases","list":{"replace":[{"time":0.4},{"time":0.5},{"time":0.6}]})"
                                              : R"("field":"releases[*].time","op":0.4)";
        gd_fresh();
        RegistryLiveReply reply;
        const auto h = begin_change(71, "a", "[{" + cast + R"("field":"timing.release","op":0.3},{)" + cast + list_edit + "}]");
        registry_live_commit(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Applied, "a moment with every event claimed waits instead of refusing the change: " + reply.reason);
        check(at<int64_t>(SPAWN0) == 400'000'000ll && at<int64_t>(SPAWN1) == (replace ? 500'000'000ll : 400'000'000ll) &&
              at<int64_t>(SPAWN2) == (replace ? 600'000'000ll : 400'000'000ll), "the list edit sets every release; the moment writes none");
        check(read("abilities", "game:fire_cast", "timing.release") == "null", "the waiting moment reads null: " + read("abilities", "game:fire_cast", "timing.release"));
        registry_live_revert(71, h, &reply);
        check(reply.outcome == RegistryLiveOutcome::Reverted && at<int64_t>(SPAWN0) == 650'000'000ll && at<int64_t>(SPAWN1) == 650'000'000ll &&
              at<int64_t>(SPAWN2) == 900'000'000ll, "both names revert");
    }
}
bool waiting_reported(const registry::FieldRef& ref, const std::string& needle) {
    return std::any_of(g_last_report.lines.begin(), g_last_report.lines.end(),
                       [&](const registry::Line& line) { return line.field == ref && line.text.find(needle) != std::string::npos; });
}
// The probe of the review: a sets timing.release 0.5, b's releases[*].time claims every release. In either order a's change stays
// applied and writes nothing while b claims all; its read is null with the reason naming b; b reverted, a's 0.5 is back at once.
void ability_fully_claimed_moment_waits_and_returns() {
    const registry::FieldRef release{"abilities", "game:fire_cast", "timing.release"};
    for (const bool moment_first : {true, false}) {
        gd_fresh();
        RegistryLiveReply reply;
        uint64_t moment = 0, list = 0;
        for (const bool is_moment : {moment_first, !moment_first}) {
            const auto h = begin_change(is_moment ? 71 : 72, is_moment ? "a" : "b", ability_edit(is_moment ? "timing.release" : "releases[*].time", is_moment ? "0.5" : "0.4"));
            registry_live_commit(is_moment ? 71 : 72, h, &reply);
            check(reply.outcome == RegistryLiveOutcome::Applied, std::string(is_moment ? "the moment" : "the list edit") + " is accepted: " + reply.reason);
            (is_moment ? moment : list) = h;
        }
        const std::string order = moment_first ? " (moment first)" : " (list edit first)";
        check(at<int64_t>(SPAWN0) == 400'000'000ll && at<int64_t>(SPAWN1) == 400'000'000ll && at<int64_t>(SPAWN2) == 400'000'000ll,
              "b sets every release, a's moment writes none" + order);
        check(read("abilities", "game:fire_cast", "timing.release") == "null", "the fully claimed moment reads null" + order + ": " + read("abilities", "game:fire_cast", "timing.release"));
        std::string value, why;
        check(registry_live_read("abilities", "game:fire_cast", "timing.release", &value, {}, 0, &why) == KILN_OK && value == "null" &&
              why == "every event of this moment is set by a list edit (b)", "the read gives the reason" + order + ": " + why);
        registry_live_publish();
        check(waiting_reported(release, "every event of this moment is set by a list edit (b)"), "the report gives the reason, naming b" + order);
        registry_live_revert(72, list, &reply);
        check(reply.outcome == RegistryLiveOutcome::Reverted && at<int64_t>(SPAWN0) == 500'000'000ll && at<int64_t>(SPAWN1) == 500'000'000ll &&
              at<int64_t>(SPAWN2) == 900'000'000ll, "b's claim ends: a's moment applies again in this world" + order + ": " + std::to_string(at<int64_t>(SPAWN0)));
        check(read("abilities", "game:fire_cast", "timing.release") == "0.5", "and reads 0.5" + order);
        registry_live_revert(71, moment, &reply);
        check(reply.outcome == RegistryLiveOutcome::Reverted && at<int64_t>(SPAWN0) == 650'000'000ll && at<int64_t>(SPAWN1) == 650'000'000ll, "the moment reverts" + order);
    }
}
void ability_event_time_claims_follow_live_changes() {
    for (bool moment_first : {false, true}) {
        gd_fresh();
        RegistryLiveReply reply;
        uint64_t moment = 0, event = 0;
        for (bool is_moment : {moment_first, !moment_first}) {
            const auto h = begin_change(is_moment ? 71 : 72, is_moment ? "a" : "b", ability_edit(is_moment ? "timing.release" : "releases[0].time", is_moment ? "0.5" : "0.8"));
            registry_live_commit(is_moment ? 71 : 72, h, &reply);
            check(reply.outcome == RegistryLiveOutcome::Applied, "each live change is accepted: " + reply.reason);
            (is_moment ? moment : event) = h;
        }
        check(at<int64_t>(SPAWN0) == 800'000'000ll && at<int64_t>(SPAWN1) == 500'000'000ll, "the rule does not depend on the mods' order");
        registry_live_revert(72, event, &reply);
        check(at<int64_t>(SPAWN0) == 500'000'000ll && at<int64_t>(SPAWN1) == 500'000'000ll, "an event rejoins the moment when its own edit is removed");
        registry_live_revert(71, moment, &reply);
        check(at<int64_t>(SPAWN0) == 650'000'000ll && at<int64_t>(SPAWN1) == 650'000'000ll, "the remaining mod reverts");
    }
    gd_fresh();
    RegistryLiveReply reply;
    const auto h = begin_change(71, "a", "[{" + cast + R"("field":"timing.cost","op":0.5},{)" + cast + R"("field":"costs[0].ignore","op":["fuel"]}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(PAY0) == 500'000'000ll && at<uint8_t>(COST_MASK0) == 0x84,
          "a non-time leaf does not claim the moment and untouched list leaves pass through: " + reply.reason);
    registry_live_revert(71, h, &reply);
}
// review-abil: list rows the list binder refuses whole (a length change, an event's absent config they set) write no event time,
// so they take no event out of a timing moment: another mod's moment stays whole and applied when such a change is refused.
void ability_refused_list_edit_claims_no_moment() {
    for (uint32_t point : {4u, 2u})
        for (const std::string& bad : {std::string(R"("field":"releases","list":"clear")"), std::string(R"("field":"releases","list":{"append":[{"time":1}]})")}) {
            gd_fresh();
            RegistryLiveReply reply;
            const auto moment = begin_change(71, "a", ability_edit("timing.release", "0.5"), point);
            registry_live_commit(71, moment, &reply);
            check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(SPAWN0) == 500'000'000ll && at<int64_t>(SPAWN1) == 500'000'000ll,
                  "the moment is written: " + reply.reason);
            const auto list = begin_change(72, "b", "[{" + cast + bad + "}]", point);
            registry_live_commit(72, list, &reply);
            check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("keeps its releases") != std::string::npos,
                  "a length change is refused: " + reply.reason);
            check(at<int64_t>(SPAWN0) == 500'000'000ll && at<int64_t>(SPAWN1) == 500'000'000ll && read("abilities", "game:fire_cast", "timing.release") == "0.5",
                  "another mod's refused list edit leaves the moment whole and applied (point " + std::to_string(point) + "): " + std::to_string(at<int64_t>(SPAWN0)));
            registry_live_revert(71, moment, &reply);
            check(reply.outcome == RegistryLiveOutcome::Reverted && at<int64_t>(SPAWN0) == 650'000'000ll && at<int64_t>(SPAWN1) == 650'000'000ll, "the moment reverts");
        }
    // every buff event's time with one event's absent config: the list binder refuses those rows, so they take no buff moment
    gd_fresh();
    RegistryLiveReply reply;
    const auto moment = begin_change(71, "a", ability_edit("timing.buff", "0.5"));
    registry_live_commit(71, moment, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<int64_t>(BUFF_EVENT0) == 500'000'000ll, "the buff moment is written: " + reply.reason);
    const auto list = begin_change(72, "b", "[{" + cast + R"("field":"buffs[*].time","op":0.3},{)" + cast + R"("field":"buffs[1].duration","op":2}])");
    registry_live_commit(72, list, &reply);
    check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("has no value of this field") != std::string::npos, "the absent config is refused: " + reply.reason);
    check(at<int64_t>(BUFF_EVENT0) == 500'000'000ll && at<int64_t>(BUFF_EVENT1) == 600'000'000ll && read("abilities", "game:fire_cast", "timing.buff") == "0.5",
          "the refused list edit leaves the buff moment applied: " + std::to_string(at<int64_t>(BUFF_EVENT0)));
    registry_live_revert(71, moment, &reply);
    check(at<int64_t>(BUFF_EVENT0) == 400'000'000ll, "the buff moment reverts");
}

// Finding 16 / lists-control: live data packs (sequences rules, not registry edits) adding stamina and fuel costs to an
// ability's PayUsageCost event are read immediately from a background thread (world != 0) via registry_live_read, reflect
// each pack's removal immediately, and report out-of-range indices as UNAVAILABLE with the list's length.
void ability_live_pack_costs_read_from_worker_thread() {
    gd_fresh();
    const uint64_t world_id = registry_live_status().world;
    check(world_id != 0, "world is live");
    const std::string p0 = "subSequences[0].events[keen::actor::PayUsageCost#0].impactValues.";
    constexpr size_t COST_STAMINA = 0x41200, COST_FUEL = 0x41204;
    Field sint;
    sint.bytes = 4, sint.vt = KILN_CV_INT, sint.is_signed = true, sint.writable = true;
    auto& S = g_gd_sections[KILN_GD_SEQUENCES];
    mem<int32_t>(COST_STAMINA, 11);
    mem<int32_t>(COST_FUEL, 13);
    S.absent.erase({CAST, p0 + "0x727d7f78"});
    S.absent.erase({CAST, p0 + "0xc8492400"});
    S.slots[{CAST, p0 + "0x727d7f78"}] = slot(A(COST_STAMINA), sint, GD_SEQUENCES, CAST, 58);
    S.slots[{CAST, p0 + "0xc8492400"}] = slot(A(COST_FUEL), sint, GD_SEQUENCES, CAST, 59);

    auto read_bg = [&](const std::string& field, std::string* out) {
        KilnResult rc = KILN_ERR_INTERNAL;
        std::thread([&] { rc = registry_live_read("abilities", "game:fire_cast", field, out, {}, world_id); }).join();
        return rc;
    };

    std::string v;
    check(read_bg("costs[0].mana", &v) == KILN_OK && v == "100", "worker thread reads game mana cost: " + v);
    check(read_bg("costs[0].stamina", &v) == KILN_OK && v == "11", "worker thread reads pack-added stamina cost: " + v);
    check(read_bg("costs[0].fuel", &v) == KILN_OK && v == "13", "worker thread reads pack-added fuel cost: " + v);
    v.clear();
    check(read_bg("costs[9].mana", &v) == KILN_ERR_UNAVAILABLE && v.find("costs has 2 elements, no element 9") != std::string::npos,
          "out-of-range cost index reports UNAVAILABLE with element count: " + v);

    // Unload cost-b (fuel)
    S.slots.erase({CAST, p0 + "0xc8492400"});
    S.absent.insert({CAST, p0 + "0xc8492400"});
    check(read_bg("costs[0].stamina", &v) == KILN_OK && v == "11", "stamina stays after fuel pack unloads: " + v);
    check(read_bg("costs[0].fuel", &v) == KILN_OK && v == "null", "fuel reads null after fuel pack unloads: " + v);

    // Unload cost-a (stamina)
    S.slots.erase({CAST, p0 + "0x727d7f78"});
    S.absent.insert({CAST, p0 + "0x727d7f78"});
    check(read_bg("costs[0].mana", &v) == KILN_OK && v == "100", "mana stays after both packs unload: " + v);
    check(read_bg("costs[0].stamina", &v) == KILN_OK && v == "null", "stamina reads null after both packs unload: " + v);
    check(read_bg("costs[0].fuel", &v) == KILN_OK && v == "null", "fuel stays null after both packs unload: " + v);
}

// (R2b's "without the hooks": on the one writer kiln.gamedata is always linked; what it can lack is this world's entries)
void without_gamedata_entries_refused() {
    g_hooks = false;
    gd_fresh();
    g_hooks = true;
    RegistryLiveReply reply;
    const auto h = begin_change(71, "a", "[{" + buff + R"("field":"duration","op":5}])");
    registry_live_commit(71, h, &reply);
    check(reply.outcome == RegistryLiveOutcome::Refused && reply.reason.find("buffs[game:buff_cdbe9c80].duration: the entry is not in this world") != std::string::npos &&
              at<int64_t>(BUFF_AT + 8) == 10'000'000'000ll,
          "without kiln.gamedata's buff in this world the registry refuses, named: " + reply.reason);
}

// P2-2: bind_section_list shares an epoch-keyed evaluation cache across all N*K bound slots, invalidates on below-band
// mutations, handles band 0 + band 1 stacking, and never poisons the cache on synthetic below overrides.
void bind_section_list_cache_and_invalidation() {
    gd_fresh();
    RegistryLiveReply reply;
    // Edit multiple leaves across all 3 release events (chance, count.max, consume -> 9 bound slots in one list)
    const auto h0 = begin_change(71, "a", "[{" + cast + R"("field":"releases[*].chance","op":1},{)" +
                                              cast + R"("field":"releases[*].count.max","op":{"add":1}},{)" +
                                              cast + R"("field":"releases[*].consume","op":false}])");
    g_section_list_eval_runs = 0;
    registry_live_commit(71, h0, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied, "multi-leaf section list commit: " + reply.reason);
    check(at<float>(rel_at(1, R_CHANCE)) == 1.0f && at<uint8_t>(rel_at(1, R_MAX)) == 3 && at<uint8_t>(rel_at(0, R_CONSUME)) == 0,
          "all release leaves updated accurately");
    check(g_section_list_eval_runs == 1,
          "band 0 section list commit runs evaluate_binding ONCE across all 9 slots + flush (got " + std::to_string(g_section_list_eval_runs) + ")");

    // Band 0 + band 1 stacking: generation-1 edit adds +1 more to releases[*].count.max.
    // During commit, band 1's pre-bind list_rows_refusal runs 1 cached band-0 evaluation before putting band 1's layers
    // (bumping store_eval_epoch), then prepare_bindings + store_flush_checked runs 1 band-0 + 1 band-1 evaluation (3 total).
    g.in->generations["b1"] = 1;
    const auto h1 = begin_change(72, "b1", "[{" + cast + R"("field":"releases[*].count.max","op":{"add":1}}])");
    g_section_list_eval_runs = 0;
    registry_live_commit(72, h1, &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && at<uint8_t>(rel_at(1, R_MAX)) == 4, "band 1 stacks on band 0 (2 + 1 + 1 = 4)");
    check(g_section_list_eval_runs == 3,
          "band 0 + band 1 section list commit runs 3 evaluations total (got " + std::to_string(g_section_list_eval_runs) + ")");
    // Pure re-evaluation flush (no rebind) runs exactly 1 evaluation per band (2 total across all bound slots).
    {
        std::string ferr;
        g_section_list_eval_runs = 0;
        store_mark_evals();
        store_flush(&ferr);
        check(g_section_list_eval_runs == 2,
              "band 0 + band 1 store_flush runs 2 evaluations total (got " + std::to_string(g_section_list_eval_runs) + ")");
    }

    // Below-band pack write invalidates store_eval_epoch() and re-evaluates both bands cleanly.
    const uint8_t pack_max = 5;
    set_owner_label(PACK, "pack oldrel");
    g_section_list_eval_runs = 0;
    store_put(PACK, kPackSeq, 16 + KILN_GD_SEQUENCES, CAST, -1, -1, A(rel_at(1, R_MAX)), 1, &pack_max, "pack: release max 5");
    std::string ferr;
    store_flush(&ferr);
    check(at<uint8_t>(rel_at(1, R_MAX)) == 7, "pack 5 + band0(+1) + band1(+1) = 7 (got " + std::to_string(at<uint8_t>(rel_at(1, R_MAX))) + ")");
    check(g_section_list_eval_runs == 2,
          "below-band pack put invalidates section-list cache once per band (got " + std::to_string(g_section_list_eval_runs) + ")");

    // Synthetic below override passed directly to LayerEval must NOT poison the cache.
    {
        std::lock_guard lock(store_mutex());
        Slot slot;
        check(store_slot_copy(A(rel_at(1, R_MAX)), &slot), "release max slot copy");
        const Layer* reg_layer = nullptr;
        for (const Layer& l : slot.layers)
            if (is_registry_layer_seq(l.seq) && !is_stack_seq(l.seq) && l.eval) reg_layer = &l;
        check(reg_layer != nullptr, "found band-0 section-list LayerEval");
        const uint8_t synth_in = 10;
        uint8_t synth_out = 0;
        std::string why;
        g_section_list_eval_runs = 0;
        check((*reg_layer->eval)(&synth_in, 1, &synth_out, &why) && synth_out == 11, "synthetic override computes 10 + 1 = 11");
        check(g_section_list_eval_runs == 1, "synthetic override ran once");
        g_section_list_eval_runs = 0;
        uint8_t eff = 0;
        check(store_effective(A(rel_at(1, R_MAX)), 1, &eff) && eff == 7 && g_section_list_eval_runs == 0,
              "cache untouched after synthetic override: still 7 with 0 re-evals (got " + std::to_string(eff) + ", runs " + std::to_string(g_section_list_eval_runs) + ")");
    }
    store_drop_owner(PACK);
    registry_live_revert(72, h1, &reply);
    registry_live_revert(71, h0, &reply);
}
}  // namespace

int main() {
    std::vector<std::string> errs;
    g_regmap = std::make_shared<registry::map::RegMap>();
    if (!registry::map::load_dir(KILN_REGMAP_DIR, "server", "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2", g_regmap.get(), &errs)) return 2;
    int failed = 0;
    const std::pair<const char*, void (*)()> tests[] = {
        {"balance_progression_notification", balance_progression_notification},
        {"balance_progression_notification_xp_rows", balance_progression_notification_xp_rows},
        {"balance_items_notification_durability_rows", balance_items_notification_durability_rows},
        {"balance_revision_moves_once_per_effective_balance_batch", balance_revision_moves_once_per_effective_balance_batch},
        {"balance_all_scalar_rows_read_write_revert", balance_all_scalar_rows_read_write_revert},
        {"balance_scalar_set_add_mul", balance_scalar_set_add_mul},
        {"balance_scalar_storage_bounds", balance_scalar_storage_bounds},
        {"balance_scalar_lists_and_export_paths", balance_scalar_lists_and_export_paths},
        {"balance_generation_bands_and_removal", balance_generation_bands_and_removal},
        {"balance_foreign_writer_is_kept_and_reported", balance_foreign_writer_is_kept_and_reported},
        {"balance_scalar_list_bounds", balance_scalar_list_bounds},
        {"balance_scalar_list_live_overflow_is_refused", balance_scalar_list_live_overflow_is_refused},
        {"balance_scalar_list_bad_index_and_length", balance_scalar_list_bad_index_and_length},
        {"balance_scalar_list_index_past_the_resident_end", balance_scalar_list_index_past_the_resident_end},
        {"balance_manual_rollback_and_reload", balance_manual_rollback_and_reload},
        {"ability_event_flags_write_read_revert", ability_event_flags_write_read_revert},
        {"ability_event_configs_absent_and_present", ability_event_configs_absent_and_present},
        {"ability_event_absent_config_edit_refused", ability_event_absent_config_edit_refused},
        {"ability_event_whole_element_leaves_absent_configs_out", ability_event_whole_element_leaves_absent_configs_out},
        {"ability_event_config_not_exact", ability_event_config_not_exact},
        {"ability_cost_fraction_refused_by_name", ability_cost_fraction_refused_by_name},
        {"ability_event_time_claim_excludes_only_that_event", ability_event_time_claim_excludes_only_that_event},
        {"ability_event_time_all_claimed_moment_waits", ability_event_time_all_claimed_moment_waits},
        {"ability_fully_claimed_moment_waits_and_returns", ability_fully_claimed_moment_waits_and_returns},
        {"ability_event_time_claims_follow_live_changes", ability_event_time_claims_follow_live_changes},
        {"ability_refused_list_edit_claims_no_moment", ability_refused_list_edit_claims_no_moment},
        {"ability_list_leaf_write_read_revert", ability_list_leaf_write_read_revert},
        {"ability_list_leaf_relative_add", ability_list_leaf_relative_add},
        {"ability_list_leaf_foreign_live_write", ability_list_leaf_foreign_live_write},
        {"ability_list_length_changes_refused", ability_list_length_changes_refused},
        {"release_members_read", release_members_read},
        {"release_members_write_read_revert", release_members_write_read_revert},
        {"release_skill_same_node_keeps_the_games_bytes", release_skill_same_node_keeps_the_games_bytes},
        {"release_member_refusals", release_member_refusals},
        {"release_whole_element_keeps_the_members_it_leaves_out", release_whole_element_keeps_the_members_it_leaves_out},
        {"release_node_reference_bytes", release_node_reference_bytes},
        {"release_member_mapping_refusal", release_member_mapping_refusal},
        {"buff_duration_read_write_revert", buff_duration_read_write_revert},
        {"buff_stacking_enum", buff_stacking_enum},
        {"buff_pack_below_and_foreign_writer", buff_pack_below_and_foreign_writer},
        {"ability_release_moves_the_moment", ability_release_moves_the_moment},
        {"ability_sound_effect_shake_and_noise_moments", ability_sound_effect_shake_and_noise_moments},
        {"ability_without_the_moment_refuses_that_entry", ability_without_the_moment_refuses_that_entry},
        {"ability_without_the_moment_reads_null", ability_without_the_moment_reads_null},
        {"data_section_binds_at_world_load", data_section_binds_at_world_load},
        {"gamedata_code_writers_in_kiln_words", gamedata_code_writers_in_kiln_words},
        {"without_gamedata_entries_refused", without_gamedata_entries_refused},
        {"buff_stacking_value_missing_names_the_kiln_field", buff_stacking_value_missing_names_the_kiln_field},
        {"ability_moment_is_written_whole", ability_moment_is_written_whole},
        {"a_reauthored_turn_tells_gamedata_after_its_flush", a_reauthored_turn_tells_gamedata_after_its_flush},
        {"buff_magnitude_read_write_revert", buff_magnitude_read_write_revert},
        {"buff_tick_interval_by_program", buff_tick_interval_by_program},
        {"ability_length_read_write_revert", ability_length_read_write_revert},
        {"ability_timing_and_length_take_any_game_duration", ability_timing_and_length_take_any_game_duration},
        {"buff_raw_map_key_read_write_revert", buff_raw_map_key_read_write_revert},
        {"buff_raw_map_key_is_its_named_field", buff_raw_map_key_is_its_named_field},
        {"buff_raw_map_key_after_a_pack_moved_the_named_field", buff_raw_map_key_after_a_pack_moved_the_named_field},
        {"P2-2 bind_section_list_cache_and_invalidation", bind_section_list_cache_and_invalidation},
        {"ability_live_pack_costs_read_from_worker_thread", ability_live_pack_costs_read_from_worker_thread},
    };
    for (const auto& [name, fn] : tests) {
        try {
            fn();
        } catch (const std::exception& e) {
            ++failed;
            std::printf("registry-live-gamedata-test: FAIL %s: %s\n", name, e.what());
        }
    }
    std::printf("registry-live-gamedata-test: %d checks, %d failed\n", checks, failed);
    return failed ? 1 : 0;
}
