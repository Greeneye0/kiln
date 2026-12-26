// SPDX-License-Identifier: MIT
// Where in its clip a creature is (anim_time.h, anim_time.cpp): graph_time_get and graph_screen_time_get over made-up
// graphs, instances and worlds in plain memory. The offsets are the ones read on the newest builds
// (docs/re/animation-graph-time.md), so the layouts here are the game's as far as the walk reads them.
//
// The fake KilnApi has only what the calls may use: every other member is null, so a hook, a stage or a subscription
// would end the test. The guarded read refuses any address outside a block made here, as SEH refuses a freed one.
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <memory>
#include <string>
#include <vector>

#include "../anim_time.cpp"

namespace {

int failures = 0, checks = 0;
#define CHECK(c)                                                     \
    do {                                                             \
        ++checks;                                                    \
        if (!(c)) {                                                  \
            ++failures;                                              \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
        }                                                            \
    } while (0)

bool near(float a, float b) { return std::fabs(a - b) < 0.0001f; }

// ---- memory ----------------------------------------------------------------------------------------------------------

struct Memory {
    std::vector<std::unique_ptr<std::vector<uint8_t>>> blocks;
    uint8_t* make(size_t n) {
        blocks.push_back(std::make_unique<std::vector<uint8_t>>(n, 0));
        return blocks.back()->data();
    }
    uint8_t* copy(const std::vector<uint8_t>& bytes) {
        uint8_t* p = make(bytes.size());
        std::memcpy(p, bytes.data(), bytes.size());
        return p;
    }
    void free(const void* p) {
        for (auto it = blocks.begin(); it != blocks.end(); ++it)
            if ((*it)->data() == p) {
                blocks.erase(it);
                return;
            }
    }
    bool readable(const void* p, size_t n) const {
        const auto at = reinterpret_cast<uintptr_t>(p);
        for (const auto& b : blocks) {
            const auto from = reinterpret_cast<uintptr_t>(b->data());
            if (at >= from && n <= b->size() && at - from <= b->size() - n) return true;
        }
        return false;
    }
};

template <class T>
void put(uint8_t* at, T v) {
    std::memcpy(at, &v, sizeof v);
}
template <class T>
void put(std::vector<uint8_t>& b, size_t at, T v) {
    std::memcpy(b.data() + at, &v, sizeof v);
}

// ---- the graph resource ----------------------------------------------------------------------------------------------

enum : uint8_t {
    kPoseResult = 1, kClip = 2, kEmptyOverride = 4, kBlend = 5, kMachine = 25, kState = 26, kTransition = 27, kByBool = 41,
    kByUint = 42, kById = 43, kLayer = 55, kContainer = 57, kContainerInput = 58, kPostInput = 59, kFeet = 62,
    kSaveCached = 64, kUseCached = 65,
};

struct Def {
    std::vector<uint8_t> bytes;
    uint32_t id() const {
        uint32_t v = 0;
        std::memcpy(&v, bytes.data(), 4);
        return v;
    }
};

Def node(uint32_t id, uint8_t type, size_t size = 16) {
    Def d{std::vector<uint8_t>(size, 0)};
    put(d.bytes, 0, id);
    put(d.bytes, 4, type);
    return d;
}
// A node that passes through: the next node's id at `at`.
Def pass(uint32_t id, uint8_t type, uint32_t child, size_t at = 8) {
    Def d = node(id, type, at + 8);
    put(d.bytes, at, child);
    return d;
}
Def clip(uint32_t id, float seconds, bool loop = true, uint8_t mode = 0, uint32_t pin = 0) {
    Def d = node(id, kClip, 212);
    put(d.bytes, 8, static_cast<uint8_t>(loop));
    put(d.bytes, 0xc, seconds);
    put(d.bytes, 0x8e, mode);
    put(d.bytes, 0x94, pin);
    return d;
}
struct Item {
    uint8_t mode;  // 0 Regular, 1 Advanced
    float seconds;
    uint32_t input;
};
Def blend(uint32_t id, const std::vector<Item>& items, bool loop = true, uint8_t loop_mode = 0) {
    Def d = node(id, kBlend, 152 + items.size() * 64);
    put(d.bytes, 8, static_cast<int32_t>(152 - 8));
    put(d.bytes, 12, static_cast<uint32_t>(items.size()));
    put(d.bytes, 0x1c, loop_mode);
    put(d.bytes, 0x94, static_cast<uint8_t>(loop));
    for (size_t i = 0; i < items.size(); ++i) {
        const size_t at = 152 + i * 64;
        put(d.bytes, at, items[i].mode);
        put(d.bytes, at + 0xc, items[i].seconds);
        put(d.bytes, at + 0x3c, items[i].input);
    }
    return d;
}
Def by_index(uint32_t id, uint8_t type, const std::vector<uint32_t>& inputs) {
    Def d = node(id, type, 52 + inputs.size() * 4);
    put(d.bytes, 0xc, static_cast<int32_t>(52 - 0xc));
    put(d.bytes, 0x10, static_cast<uint32_t>(inputs.size()));
    for (size_t i = 0; i < inputs.size(); ++i) put(d.bytes, 52 + i * 4, inputs[i]);
    return d;
}

std::vector<uint8_t> resource(uint32_t root, const std::vector<Def>& defs) {
    constexpr size_t kHeader = 212;
    std::vector<uint8_t> b(kHeader + defs.size() * 12, 0);
    put(b, 0x88, root);
    put(b, 0x9c, static_cast<int32_t>(kHeader - 0x9c));
    put(b, 0xa0, static_cast<uint32_t>(defs.size()));
    for (size_t i = 0; i < defs.size(); ++i) {
        const size_t field = kHeader + i * 12 + 4, at = b.size();
        put(b, field, static_cast<int32_t>(at - field));
        b.insert(b.end(), defs[i].bytes.begin(), defs[i].bytes.end());
    }
    return b;
}

// ---- the game ----------------------------------------------------------------------------------------------------------

constexpr uint32_t kStride = 0xfd0, kStateBytes = 0x200, kCapacity = 64;
constexpr uint32_t kServerWorld = 0x1000, kClientWorld = 0x2000;
constexpr uint32_t kGraphAt = 4;  // AnimationGraphResourceComponent2.animationGraph, made up
constexpr uint32_t kStateAt = 8;  // animationStateId in the graph input, made up
// A world's tables down to a template's slot. The map's offsets are the game's; the others are made up, so a mixed-up
// offset reads something else.
constexpr uint32_t kStorage = 0x40, kEntityMap = 0x148, kTemplateMap = 0x30, kEntitySlots = 16;
constexpr uint32_t kRecArchetype = 0x18, kRecChunk = 0x20, kRecIndex = 0x30, kColumns = 0x80, kColumn = 0x48;
constexpr uint16_t kGraphType = 70;  // the graph component's number: in the second word of an archetype's bits

struct Instance {
    uint8_t *at = nullptr, *states = nullptr, *bits = nullptr, *keys = nullptr, *values = nullptr;
    std::map<uint32_t, uint32_t> slot;  // node id -> its state's place
    uint8_t* state(uint32_t id) { return states + slot.at(id) * kStateBytes; }
};

struct Entity {
    std::map<uint32_t, std::pair<uint8_t*, uint32_t>> components;
    uint8_t *record = nullptr, *archetype = nullptr, *chunk = nullptr;
};

struct World {
    uint8_t *sys = nullptr, *generations = nullptr, *instances = nullptr;
    uint8_t *at = nullptr, *registry = nullptr, *bits = nullptr, *keys = nullptr, *values = nullptr;
    std::map<KilnEntity, Entity> entities;
};

struct Game {
    Memory memory;
    std::map<uint32_t, World> worlds;
    std::map<std::vector<uint8_t>, std::pair<const uint8_t*, size_t>> resources;  // by GUID
    std::map<std::string, int64_t> constants, enums;
    std::map<std::string, uint32_t> fields, sizes;
    bool feature = true, tick = true, client_thread = true, in_program = false;
    uint32_t side = KILN_SIDE_SERVER;
    int calls = 0;  // every call of the fake api and its services
    int reads = 0;
    // the update counter the next reads of it move on by one, this many times
    const void* moving = nullptr;
    int moves = 0;
    // an evaluation that begins right after this was read: it stamps the graph's root with the counter
    const void* begins_after = nullptr;
    uint8_t* root_state = nullptr;
    std::vector<std::string> logs, reports;
};
Game g;

// The world at an address, as the service is given it.
World* world_at(uintptr_t address) {
    for (auto& [kind, w] : g.worlds)
        if (reinterpret_cast<uintptr_t>(w.at) == address) return &w;
    return nullptr;
}
uintptr_t address_of(uint32_t kind) {
    const auto it = g.worlds.find(kind);
    return it == g.worlds.end() ? 0 : reinterpret_cast<uintptr_t>(it->second.at);
}
const Entity* entity_at(uintptr_t w, KilnEntity e) {
    const World* world = world_at(w);
    if (!world) return nullptr;
    const auto it = world->entities.find(e);
    return it == world->entities.end() ? nullptr : &it->second;
}

const char* kNs = "keen::anim_graph::runtime_graph::";

void reflection() {
    const std::pair<const char*, int> types[] = {
        {"PoseResult", 1},          {"SampleAnimationClip", 2}, {"EmptyOverridePose", 4},   {"BlendSpace_1D", 5},
        {"StateMachine", 25},       {"StateMachineState", 26},  {"StateMachineTransition", 27},
        {"SelectPoseByBool", 41},   {"SelectPoseByUint", 42},   {"SelectPoseByParameterId", 43},
        {"LayerBlend", 55},         {"Container", 57},          {"ContainerInput", 58},     {"PostProcessInput", 59},
        {"GenericFeetIKSolver", 62}, {"SaveCachedPose", 64},    {"UseCachedPose", 65},
    };
    for (const auto& [name, value] : types) g.enums[name] = value;
    const std::pair<const char*, uint32_t> fields[] = {
        {"PoseResultNodeDefinition.input", 8},
        {"LayerBlendNodeDefinition.base", 8},
        {"ContainerNodeDefinition.poseResult", 8},
        {"ContainerInputNodeDefinition.inputPose", 8},
        {"StateMachineStateNodeDefinition.poseResult", 16},
        {"GenericFeetIKSolverNodeDefinition.inputPose", 16},
        {"SaveCachedPoseNodeDefinition.inputPose", 8},
        {"UseCachedPoseNodeDefinition.cachedPose", 8},
        {"SelectPoseByUintNodeDefinition.inputPoses", 12},
        {"SelectPoseByParameterIdNodeDefinition.inputPoses", 12},
        {"AnimationGraphResource2_0.rootNode", 0x88},
        {"AnimationGraphResource2_0.nodeDefinitions", 0x9c},
        {"AnimationNodeDefinition.id", 0},
        {"AnimationNodeDefinition.type", 4},
        {"SampleAnimationClipNodeDefinition.loop", 8},
        {"SampleAnimationClipNodeDefinition.animationDuration", 0xc},
        {"SampleAnimationClipNodeDefinition.loopMode", 0x8e},
        {"SampleAnimationClipNodeDefinition.progressionPin", 0x94},
        {"BlendSpace_1DNodeDefinition.items", 8},
        {"BlendSpace_1DNodeDefinition.loopMode", 0x1c},
        {"BlendSpace_1DNodeDefinition.loop", 0x94},
        {"BlendSpace_1DItemRuntime.mode", 0},
        {"BlendSpace_1DItemRuntime.animationDuration", 0xc},
        {"BlendSpace_1DItemRuntime.inputId", 0x3c},
    };
    for (const auto& [name, offset] : fields) g.fields[kNs + std::string(name)] = offset;
    for (const auto& [name, offset] : fields) {
        const std::string s = name;
        g.sizes[kNs + s.substr(0, s.find('.'))] = 0x100;
    }
    g.sizes[kNs + std::string("BlendSpace_1DItemRuntime")] = 64;
    const std::pair<const char*, uint32_t> entity_types[] = {
        {"keen::ecs::AnimationGraphResourceComponent2", 24},
        {"keen::ecs::ServerAnimationGraphInput", 600},
        {"keen::ecs::ClientAnimationGraphInput", 600},
    };
    for (const auto& [name, size] : entity_types) g.sizes[name] = size;
    g.fields["keen::ecs::AnimationGraphResourceComponent2.animationGraph"] = kGraphAt;
    g.fields["keen::ecs::ServerAnimationGraphInput.animationStateId"] = kStateAt;
    g.fields["keen::ecs::ClientAnimationGraphInput.animationStateId"] = kStateAt;
}

void sigdb() {
    const std::pair<const char*, int64_t> values[] = {
        {"anim/sys.generations", 0x50},     {"anim/sys.instances", 0x38},      {"anim/instance.stride", kStride},
        {"anim/instance.states", 0x10},     {"anim/instance.nodes", 0x4b0},    {"anim/instance.updates", 0x420},
        {"anim/instance.force_loop", 0xfc6}, {"anim/map.bits", 8},             {"anim/map.cap", 0x10},
        {"anim/map.keys", 0x28},            {"anim/map.values", 0x40},         {"anim/map.count", 0x54},
        {"anim/nodeval.def", 8},            {"anim/nodeval.state", 0xc},       {"anim/clip.time", 0x18},
        {"anim/blend.share", 8},            {"anim/blend.weight", 0x10},       {"anim/blend.lower", 0x18},
        {"anim/blend.upper", 0x1c},         {"anim/machine.current", 8},       {"anim/machine.transitions", 0xc},
        {"anim/select.value", 8},           {"anim/transition.count", 8},      {"anim/transition.stride", 0x28},
        {"anim/transition.order", 0x25},    {"anim/graph.root", 0x88},         {"anim/graph.nodes", 0x9c},
        {"anim/graph.node_count", 0xa0},    {"anim/node.type", 4},             {"anim/clipdef.duration", 0xc},
        {"anim/node.stamp", 4},
        {"anim/clipdef.loop", 8},           {"anim/clipdef.loop_mode", 0x8e},  {"anim/select.inputs", 0xc},
    };
    for (const auto& [name, v] : values) g.constants[name] = v;
}

// ---- the fake api ----------------------------------------------------------------------------------------------------

std::string text(KilnStr s) { return std::string(s.ptr, s.len); }

KilnApi g_fake_api{};
KilnWorldApi g_fake_world{};
KilnAssetsApi g_fake_assets{};
KilnCapsApi g_fake_caps{};

void install() {
    g_fake_api = {};
    g_fake_api.size = sizeof g_fake_api;
    g_fake_api.log = [](KilnOwner, int32_t, KilnStr) {};
    g_fake_api.feature = [](KilnStr) {
        ++g.calls;
        return g.feature;
    };
    g_fake_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        ++g.calls;
        const auto it = g.constants.find(text(name));
        if (it == g.constants.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    g_fake_api.service = [](KilnStr name, uint32_t) -> const void* {
        ++g.calls;
        if (text(name) == KILN_WORLD_SERVICE) return &g_fake_world;
        if (text(name) == KILN_ASSETS_SERVICE) return &g_fake_assets;
        if (text(name) == KILN_CAPS_SERVICE) return &g_fake_caps;
        return nullptr;
    };
    g_fake_api.on_tick_thread = [] { return g.tick; };
    g_fake_api.side = []() -> uint32_t { return g.side; };
    g_fake_api.world = [](uint32_t kind) -> uintptr_t {
        ++g.calls;
        return kind == KILN_WORLD_CLIENT ? address_of(kClientWorld) : 0;
    };
    g_fake_api.on_world_thread = [](uint32_t) { return g.client_thread; };
    g_fake_api.singleton = [](uintptr_t w, KilnStr name) -> uintptr_t {
        ++g.calls;
        const World* world = world_at(w);
        return text(name) == "AnimationGraphSystem" && world ? reinterpret_cast<uintptr_t>(world->sys) : 0;
    };
    g_fake_world = {};
    g_fake_world.header.size = sizeof g_fake_world;
    g_fake_world.in_program = []() -> uint32_t { return g.in_program; };
    g_fake_assets = {};
    g_fake_assets.header.size = sizeof g_fake_assets;
    g_fake_assets.resource_data = [](const KilnAssetKey* key, const void** ptr, size_t* len) -> KilnResult {
        ++g.calls;
        const auto it = g.resources.find(std::vector<uint8_t>(key->guid, key->guid + 16));
        if (it == g.resources.end() || key->type != kcr::fnv1a("keen::anim_graph::runtime_graph::AnimationGraphResource2_0"))
            return KILN_ERR_NOT_FOUND;
        *ptr = it->second.first;
        *len = it->second.second;
        return KILN_OK;
    };
    g_fake_caps = {};
    g_fake_caps.header.size = sizeof g_fake_caps;
    g_fake_caps.report = [](KilnOwner, KilnStr name, uint32_t, uint32_t, KilnStr why) -> KilnResult {
        g.reports.push_back(text(name) + ": " + text(why));
        return KILN_OK;
    };
}

// ---- a creature ------------------------------------------------------------------------------------------------------

constexpr KilnEntity kBeast = 4000;

struct Creature {
    uint32_t world;
    Instance inst;
    uint8_t* graph = nullptr;
    size_t graph_size = 0;
    KilnEntity id = kBeast;

    uint8_t* state(uint32_t node_id) { return inst.state(node_id); }
    uint8_t* def(uint32_t node_id) {
        uint32_t count = 0;
        int32_t rel = 0;
        std::memcpy(&rel, graph + 0x9c, 4);
        std::memcpy(&count, graph + 0xa0, 4);
        for (uint32_t i = 0; i < count; ++i) {
            uint8_t* field = graph + 0x9c + rel + i * 12 + 4;
            int32_t at = 0;
            std::memcpy(&at, field, 4);
            uint32_t own = 0;
            std::memcpy(&own, field + at, 4);
            if (own == node_id) return field + at;
        }
        return nullptr;
    }
};

void make_world(World& w) {
    Memory& m = g.memory;
    w.sys = m.make(0x100);
    w.generations = m.make(8);
    w.instances = m.make(kStride * 4);
    put(w.sys + 0x50, w.generations);
    put(w.sys + 0x38, w.instances);
    w.at = m.make(0x200);
    w.registry = m.make(0x100);
    w.bits = m.make(8);
    w.keys = m.make(4 * kEntitySlots);
    w.values = m.make(8 * kEntitySlots);
    put(w.at + kStorage, w.registry);
    uint8_t* map = w.at + kStorage + kEntityMap;
    put(map + 8, w.bits);
    put(map + 0x10, uint64_t{kEntitySlots});
    put(map + 0x28, w.keys);
    put(map + 0x40, w.values);
}

// The entity's record in the world's entity map, where the game's own find would look for it, and its archetype and chunk.
Entity& add_entity(World& w, KilnEntity id) {
    Memory& m = g.memory;
    Entity& e = w.entities[id];
    e.record = m.make(0x60);
    e.archetype = m.make(0x200);
    e.chunk = m.make(0x100);
    put(e.record + 0x10, id);
    put(e.record + kRecArchetype, e.archetype);
    put(e.record + kRecChunk, e.chunk);
    put(e.record + kRecIndex, 3u);
    put(e.archetype + 8, uint64_t{1} << (kGraphType - 64));
    put(e.archetype + kColumns + 2 * kGraphType, static_cast<uint16_t>(kColumn));
    uint64_t used = 0;
    std::memcpy(&used, w.bits, sizeof used);
    uint32_t at = kcr::record_read::id_hash(id) & (kEntitySlots - 1);
    while ((used >> at) & 1) at = (at + 1) % kEntitySlots;
    put(w.bits, used | uint64_t{1} << at);
    put(w.keys + 4 * at, id);
    put(w.values + 8 * at, e.record);
    return e;
}

// A creature of `world` whose graph is `defs` from `root`, in slot `slot` of the world's pool.
Creature spawn(uint32_t root, const std::vector<Def>& defs, uint32_t world = kServerWorld, KilnEntity id = kBeast,
               uint32_t slot = 0) {
    Memory& m = g.memory;
    World& w = g.worlds[world];
    if (!w.at) make_world(w);
    Creature c{world, {}, nullptr, 0, id};
    const std::vector<uint8_t> bytes = resource(root, defs);
    c.graph = m.copy(bytes);
    c.graph_size = bytes.size();
    std::vector<uint8_t> guid(16, 0);
    guid[0] = static_cast<uint8_t>(slot + 1);
    guid[1] = world == kServerWorld ? 1 : 2;
    g.resources[guid] = {c.graph, c.graph_size};

    Instance& in = c.inst;
    in.at = w.instances + kStride * slot;
    std::memset(in.at, 0, kStride);
    in.states = m.make(kStateBytes * (defs.size() + 1));
    in.bits = m.make(8 * ((kCapacity + 63) / 64));
    in.keys = m.make(4 * kCapacity);
    in.values = m.make(16 * kCapacity);
    put(in.at + 0x10, in.states);
    put(in.at + 0x420, 7u);
    uint8_t* map = in.at + 0x4b0;
    put(map + 8, in.bits);
    put(map + 0x10, static_cast<uint64_t>(kCapacity));
    put(map + 0x28, in.keys);
    put(map + 0x40, in.values);
    put(map + 0x54, static_cast<uint32_t>(defs.size()));
    uint64_t bits = 0;
    for (size_t i = 0; i < defs.size(); ++i) {
        const uint32_t node_id = defs[i].id();
        uint32_t at = node_id & (kCapacity - 1);
        while ((bits >> at) & 1) at = (at + 1) % kCapacity;
        bits |= uint64_t{1} << at;
        put(in.keys + 4 * at, node_id);
        put(in.values + 16 * at + 8, static_cast<uint16_t>(i));
        put(in.values + 16 * at + 0xc, static_cast<uint32_t>(i * kStateBytes));
        in.slot[node_id] = static_cast<uint32_t>(i);
        put(in.states + i * kStateBytes + 4, 6u);  // evaluated when the counter stood at 6; it was counted after that
    }
    put(in.bits, bits);

    const uint32_t generation = 5;
    w.generations[slot] = static_cast<uint8_t>(generation);
    const uint32_t handle = slot | ((generation + 1) << 24);
    Entity& e = add_entity(w, id);
    uint8_t* graph_component = m.make(8);
    put(graph_component, handle);
    uint8_t* input = m.make(600);
    put(input + kStateAt, 0xabcd0000u + slot);
    const bool server = world == kServerWorld;
    e.components[kcr::ecs_hash(server ? "ServerAnimationGraphComponent2" : "AnimationGraphComponent2")] = {graph_component, 8};
    e.components[kcr::ecs_hash(server ? "ServerAnimationGraphInput" : "ClientAnimationGraphInput")] = {input, 600};
    uint8_t* value = m.make(24);
    std::memcpy(value + kGraphAt, guid.data(), 16);
    put(e.chunk + kColumn + 3 * 8, value);
    return c;
}

void fresh() {
    g = Game{};
    reflection();
    sigdb();
    install();
    kcr::g_api = &g_fake_api;
    kcr::F = {};
    kcr::F.slots = kcr::F.reflection = true;
    kcr::L = {};
    kcr::L.world_storage = kStorage;
    kcr::L.tpl_map = kTemplateMap;
    kcr::L.entity_map = kEntityMap;
    kcr::L.map_cap = 0x10;
    kcr::L.map_values = 0x40;
    kcr::L.rec_archetype = kRecArchetype;
    kcr::L.rec_chunk = kRecChunk;
    kcr::L.rec_index = kRecIndex;
    kcr::L.tpl_columns = kColumns;
    kcr::anim_time_reset_for_test();
}

KilnCreatureClipTime ask(KilnEntity e = kBeast, KilnResult want = KILN_OK) {
    KilnCreatureClipTime t{};
    t.size = sizeof t;
    const KilnResult rc = kcr::graph_time_get_api(e, &t);
    CHECK(rc == want);
    return t;
}
KilnCreatureClipTime ask_screen(KilnEntity e = kBeast, KilnResult want = KILN_OK) {
    KilnCreatureClipTime t{};
    t.size = sizeof t;
    const KilnResult rc = kcr::graph_screen_time_get_api(e, &t);
    CHECK(rc == want);
    return t;
}

// root PoseResult 1 -> the node 2
std::vector<Def> under_root(std::vector<Def> rest) {
    rest.insert(rest.begin(), pass(1, kPoseResult, 2));
    return rest;
}

// ---------------------------------------------------------------------------------------------- the tests ----

// Nothing is read, hooked or subscribed until a mod asks; after that only lookups.
void nothing_until_asked() {
    fresh();
    Creature c = spawn(1, under_root({clip(2, 2.0f)}));
    put(c.state(2) + 0x18, 0.5f);
    CHECK(g.calls == 0 && g.reads == 0 && g.logs.empty() && g.reports.empty());
    for (int i = 0; i < 1000; ++i) ask();
    CHECK(g.reports.empty());
    g.calls = g.reads = 0;
    const KilnCreatureClipTime t = ask();
    CHECK(t.status == KILN_CLIP_TIME_KNOWN);
    // the cost of one call once the build is read, for a clip right under the root
    std::printf("one call: %d guarded reads, %d calls into the core and its services\n", g.reads, g.calls);
    CHECK(g.reads > 0 && g.reads <= 75);
    CHECK(g.calls <= 3);
}

void clips() {
    fresh();
    Creature c = spawn(1, under_root({clip(2, 2.0f)}));
    put(c.state(2) + 0x18, 0.5f);
    KilnCreatureClipTime t = ask();
    CHECK(t.status == KILN_CLIP_TIME_KNOWN && near(t.share, 0.25f) && near(t.length, 2.0f) && t.node == 2);
    CHECK(t.flags == (KILN_CLIP_TIME_F_LENGTH | KILN_CLIP_TIME_F_LOOPS));
    CHECK(t.state == 0xabcd0000u);

    // held at its end; a float's last bit past it is still the end; below 0 is the start
    put(c.def(2) + 8, uint8_t{0});
    put(c.state(2) + 0x18, 2.0f);
    t = ask();
    CHECK(t.status == KILN_CLIP_TIME_KNOWN && near(t.share, 1.0f) && !(t.flags & KILN_CLIP_TIME_F_LOOPS));
    put(c.state(2) + 0x18, 2.001f);
    t = ask();
    CHECK(t.status == KILN_CLIP_TIME_KNOWN && t.share == 1.0f);
    put(c.state(2) + 0x18, -0.1f);
    CHECK(ask().share == 0.0f);

    // loop modes: 0 as the clip's `loop`, 1 yes, 2 no; the instance's force loop beats them all
    const struct {
        uint8_t loop, mode, forced;
        bool loops;
    } cases[] = {{0, 0, 0, false}, {1, 0, 0, true}, {0, 1, 0, true}, {1, 2, 0, false}, {0, 2, 1, true}, {0, 0, 1, true}};
    put(c.state(2) + 0x18, 1.0f);
    for (const auto& k : cases) {
        put(c.def(2) + 8, k.loop);
        put(c.def(2) + 0x8e, k.mode);
        put(c.inst.at + 0xfc6, k.forced);
        t = ask();
        CHECK(t.status == KILN_CLIP_TIME_KNOWN && !!(t.flags & KILN_CLIP_TIME_F_LOOPS) == k.loops);
    }

    // far past the end is no clip's time, unless a number places the clip
    put(c.state(2) + 0x18, 3.0f);
    CHECK(ask().status == KILN_CLIP_TIME_UNREADABLE);
    put(c.def(2) + 0x94, 0x55u);
    t = ask();
    CHECK(t.status == KILN_CLIP_TIME_KNOWN && t.share == 1.0f);

    // a part that ends with the clip is held a millionth before it (kiln.playeranim's clip_part.h): that is the end
    put(c.state(2) + 0x18, 2.0f * (1 - 1e-6f));
    CHECK(ask().share == 1.0f);
    put(c.state(2) + 0x18, 2.0f * (1 - 1e-5f));
    CHECK(ask().share < 1.0f && near(ask().share, 1.0f));
    put(c.def(2) + 0x94, 0u);  // a clip that runs by itself says what it is
    put(c.state(2) + 0x18, 2.0f * (1 - 1e-6f));
    CHECK(ask().share < 1.0f);

    // a still picture has nothing to be far into
    put(c.def(2) + 0xc, 0.0f);
    t = ask();
    CHECK(t.status == KILN_CLIP_TIME_NO_CLIP && t.share == 0 && t.length == 0 && t.node == 0 && t.flags == 0);
    put(c.def(2) + 0xc, NAN);
    CHECK(ask().status == KILN_CLIP_TIME_UNREADABLE);
}

void blends() {
    fresh();
    // the items' own lengths, and an "Advanced" one whose length is the clip its input ends in
    Creature c = spawn(1, under_root({blend(2, {{0, 0.6f, 0}, {0, 1.0f, 0}, {1, 9.0f, 3}, {1, 9.0f, 5}}), clip(3, 1.7f),
                                      node(5, kEmptyOverride)}));
    uint8_t* s = c.state(2);
    put(s + 8, 0.5f);
    put(s + 0x10, 0.0f);
    put(s + 0x18, int32_t{0});
    put(s + 0x1c, int32_t{1});
    KilnCreatureClipTime t = ask();
    CHECK(t.status == KILN_CLIP_TIME_KNOWN && near(t.share, 0.5f) && near(t.length, 0.6f) && t.node == 2);
    CHECK(t.flags == (KILN_CLIP_TIME_F_LENGTH | KILN_CLIP_TIME_F_LOOPS));
    put(s + 0x10, 0.5f);
    CHECK(near(ask().length, 0.8f));
    put(s + 0x10, 1.0f);
    CHECK(near(ask().length, 1.0f));
    put(s + 0x1c, int32_t{-1});  // one item
    CHECK(near(ask().length, 0.6f));
    put(s + 0x18, int32_t{-1});
    put(s + 0x1c, int32_t{1});
    CHECK(near(ask().length, 1.0f));

    put(s + 0x1c, int32_t{2});  // Advanced, ends in a clip
    CHECK(near(ask().length, 1.7f));
    put(s + 0x1c, int32_t{3});  // Advanced, ends in an empty pose: how far is known, how long not
    t = ask();
    CHECK(t.status == KILN_CLIP_TIME_KNOWN && near(t.share, 0.5f) && t.length == 0 && !(t.flags & KILN_CLIP_TIME_F_LENGTH));

    put(s + 0x1c, int32_t{-1});
    CHECK(ask().status == KILN_CLIP_TIME_NO_CLIP);
    put(s + 0x1c, int32_t{4});  // past the list
    CHECK(ask().status == KILN_CLIP_TIME_UNREADABLE);
    put(s + 0x1c, int32_t{1});
    put(s + 8, 1.5f);
    CHECK(ask().status == KILN_CLIP_TIME_UNREADABLE);

    // a blend's own loop mode; the force loop is a clip's alone
    put(s + 8, 0.25f);
    put(c.def(2) + 0x1c, uint8_t{2});
    put(c.inst.at + 0xfc6, uint8_t{1});
    CHECK(!(ask().flags & KILN_CLIP_TIME_F_LOOPS));
    put(c.def(2) + 0x1c, uint8_t{1});
    CHECK(ask().flags & KILN_CLIP_TIME_F_LOOPS);
}

void the_way() {
    fresh();
    // a layer's base counts, never the layer
    Creature c = spawn(1, under_root({pass(2, kLayer, 3), clip(3, 1.0f), clip(4, 5.0f)}));
    put(c.def(2) + 0xc, 4u);  // the layer's own pose
    put(c.state(3) + 0x18, 0.5f);
    CHECK(ask().node == 3);

    // choices: by bool the state holds the node (0: nothing), by number it holds the index
    fresh();
    c = spawn(1, under_root({node(2, kByBool), clip(3, 1.0f)}));
    put(c.state(2) + 8, 3u);
    CHECK(ask().node == 3);
    put(c.state(2) + 8, 0u);
    CHECK(ask().status == KILN_CLIP_TIME_NO_CLIP);
    for (const uint8_t type : {kByUint, kById}) {
        fresh();
        c = spawn(1, under_root({by_index(2, type, {3, 4}), clip(3, 1.0f), clip(4, 2.0f)}));
        put(c.state(2) + 8, uint64_t{1});
        CHECK(ask().node == 4);
        put(c.state(2) + 8, uint64_t{0});
        CHECK(ask().node == 3);
        put(c.state(2) + 8, uint64_t{2});
        CHECK(ask().status == KILN_CLIP_TIME_UNREADABLE);
    }

    // a cached pose, a container and its input, the feet solver's other field
    fresh();
    c = spawn(1, under_root({pass(2, kUseCached, 3), pass(3, kSaveCached, 4), pass(4, kContainer, 5),
                             pass(5, kContainerInput, 6), pass(6, kFeet, 7, 16), clip(7, 1.0f)}));
    CHECK(ask().node == 7);

    // nested machines: the state each is in; a running transition says so and gives the incoming state's
    fresh();
    c = spawn(1, under_root({node(2, kMachine), pass(3, kState, 5, 16), pass(4, kState, 8, 16), node(5, kMachine),
                             pass(6, kState, 7, 16), clip(7, 1.0f), clip(8, 4.0f)}));
    put(c.state(2) + 8, 3u);
    put(c.state(5) + 8, 6u);
    put(c.state(7) + 0x18, 0.25f);
    KilnCreatureClipTime t = ask();
    CHECK(t.status == KILN_CLIP_TIME_KNOWN && t.node == 7 && near(t.share, 0.25f) && !(t.flags & KILN_CLIP_TIME_F_FADING));
    uint8_t* slot = c.state(2) + 0xc + 3 * 0x28;
    put(slot, 3u);  // from
    put(slot + 0x25, uint8_t{1});
    CHECK(ask().flags & KILN_CLIP_TIME_F_FADING);
    put(c.state(2) + 8, 4u);  // the target counts from its first step
    CHECK(ask().node == 8);
    put(slot + 0x25, uint8_t{0});  // a free slot
    CHECK(!(ask().flags & KILN_CLIP_TIME_F_FADING));
    put(slot, 0u);
    put(slot + 0x25, uint8_t{1});
    CHECK(!(ask().flags & KILN_CLIP_TIME_F_FADING));

    // a machine leads to a state, or what was read is not a machine's
    put(c.state(2) + 8, 7u);
    CHECK(ask().status == KILN_CLIP_TIME_UNREADABLE);
    put(c.state(2) + 8, 0u);
    CHECK(ask().status == KILN_CLIP_TIME_NO_CLIP);

    // nothing to be far into
    fresh();
    c = spawn(1, under_root({node(2, kEmptyOverride)}));
    CHECK(ask().status == KILN_CLIP_TIME_NO_CLIP);
    fresh();
    c = spawn(1, under_root({node(2, kTransition)}));
    CHECK(ask().status == KILN_CLIP_TIME_NO_CLIP);

    // the post process input starts at the root again: only ever met below the post process root, so here it is a circle
    fresh();
    c = spawn(1, under_root({node(2, kPostInput)}));
    CHECK(ask().status == KILN_CLIP_TIME_UNREADABLE);
}

void damage() {
    const auto make = [] {
        fresh();
        Creature c = spawn(1, under_root({pass(2, kContainer, 3), clip(3, 1.0f)}));
        put(c.state(3) + 0x18, 0.5f);
        CHECK(ask().status == KILN_CLIP_TIME_KNOWN);
        return c;
    };
    const auto unreadable = [] {
        const KilnCreatureClipTime t = ask();
        CHECK(t.status == KILN_CLIP_TIME_UNREADABLE && t.share == 0 && t.node == 0 && t.flags == 0);
    };
    Creature c = make();
    put(c.def(3), 99u);  // the definition's id is not the one asked for
    unreadable();

    c = make();
    put(c.graph + 0xa0, 2u);  // an index past the list
    unreadable();

    c = make();
    put(c.inst.at + 0x4b0 + 0x10, uint64_t{63});  // no power of two
    unreadable();

    c = make();
    put(c.inst.at + 0x4b0 + 0x54, uint32_t{kCapacity + 1});  // more than it holds
    unreadable();

    c = make();
    put(c.def(2) + 8, 2u);  // a circle
    unreadable();

    c = make();
    put(c.graph + 212 + 2 * 12 + 4, int32_t{1 << 20});  // a definition outside the graph
    unreadable();

    c = make();
    g.memory.free(c.inst.states);
    unreadable();

    c = make();
    g.worlds[kServerWorld].generations[0] = 6;  // the slot is another instance's by now
    unreadable();
    g.worlds[kServerWorld].generations[0] = 5;
    CHECK(ask().status == KILN_CLIP_TIME_KNOWN);

    // each failed check is logged once, by name
    c = make();
    put(c.def(3), 99u);
    g.logs.clear();
    for (int i = 0; i < 5; ++i) unreadable();
    CHECK(g.logs.size() == 1 && g.logs[0].find("'node'") != std::string::npos);
}

void what_is_not_there() {
    fresh();
    Creature c = spawn(1, under_root({clip(2, 1.0f)}));
    CHECK(ask(kBeast + 1).status == KILN_CLIP_TIME_NO_CREATURE);
    Entity& e = g.worlds[kServerWorld].entities[kBeast];
    const auto components = e.components;
    e.components.erase(kcr::ecs_hash("ServerAnimationGraphComponent2"));
    CHECK(ask().status == KILN_CLIP_TIME_NO_GRAPH);
    e.components = components;
    put(e.archetype + 8, uint64_t{0});  // its template names no graph
    CHECK(ask().status == KILN_CLIP_TIME_NO_GRAPH);
    put(e.archetype + 8, uint64_t{1} << (kGraphType - 64));
    put(e.archetype + kColumns + 2 * kGraphType, uint16_t{0});  // a component without a column: no slot to read
    CHECK(ask().status == KILN_CLIP_TIME_NO_GRAPH);
    put(e.archetype + kColumns + 2 * kGraphType, static_cast<uint16_t>(kColumn));
    const auto resources = g.resources;
    g.resources.clear();  // the graph is not loaded
    CHECK(ask().status == KILN_CLIP_TIME_NO_GRAPH);
    g.resources = resources;
    put(c.inst.at + 0x420, 0u);
    CHECK(ask().status == KILN_CLIP_TIME_NOT_RUN_YET);
    put(c.inst.at + 0x420, 1u);
    CHECK(ask().status == KILN_CLIP_TIME_KNOWN);
    // no input to read the state from: the time is told all the same
    e.components.erase(kcr::ecs_hash("ServerAnimationGraphInput"));
    const KilnCreatureClipTime t = ask();
    CHECK(t.status == KILN_CLIP_TIME_KNOWN && t.state == 0);

    KilnCreatureClipTime small{};
    small.size = sizeof small - 4;
    CHECK(kcr::graph_time_get_api(kBeast, &small) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(kcr::graph_time_get_api(kBeast, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    small.size = sizeof small;
    CHECK(kcr::graph_time_get_api(0, &small) == KILN_ERR_INVALID_ARGUMENT);
}

// The entity's record is found as the game finds it, without the game's own call.
void records() {
    fresh();
    Creature c = spawn(1, under_root({clip(2, 1.0f)}));
    put(c.state(2) + 0x18, 0.5f);
    World& w = g.worlds[kServerWorld];
    // a map that is all but full: every entity but one stands behind others, some past the map's end
    for (uint32_t i = 1; i + 1 < kEntitySlots; ++i) add_entity(w, kBeast + i * 0x10001);
    const kcr::record_read::Layout at{.storage = kStorage, .entities = kEntityMap, .bits = 8, .cap = 0x10, .keys = 0x28,
                                      .values = 0x40, .archetype = kRecArchetype, .chunk = kRecChunk, .index = kRecIndex,
                                      .columns = kColumns};
    for (const auto& [id, e] : w.entities)
        CHECK(kcr::record_read::record_of(kcr::Guarded{}, at, address_of(kServerWorld), id) ==
              reinterpret_cast<uintptr_t>(e.record));
    CHECK(ask().status == KILN_CLIP_TIME_KNOWN);
    CHECK(ask(kBeast + 7).status == KILN_CLIP_TIME_NO_CREATURE);
    // a full map without the entity ends all the same
    put(w.bits, uint64_t{0xffff});
    CHECK(ask(kBeast + 7).status == KILN_CLIP_TIME_NO_CREATURE);

    // the record is another entity's by now; the map is no map; the creature's memory is gone
    Entity& e = w.entities[kBeast];
    put(e.record + 0x10, kBeast + 1);
    CHECK(ask().status == KILN_CLIP_TIME_NO_CREATURE);
    put(e.record + 0x10, kBeast);
    CHECK(ask().status == KILN_CLIP_TIME_KNOWN);
    uint8_t* cap = w.at + kStorage + kEntityMap + 0x10;
    for (const uint64_t bad : {uint64_t{0}, uint64_t{12}}) {
        put(cap, bad);
        CHECK(ask().status == KILN_CLIP_TIME_NO_CREATURE);
    }
    put(cap, uint64_t{kEntitySlots});
    CHECK(ask().status == KILN_CLIP_TIME_KNOWN);
    g.memory.free(e.record);
    CHECK(ask().status == KILN_CLIP_TIME_NO_CREATURE);
}

void changed_while_read() {
    fresh();
    Creature c = spawn(1, under_root({clip(2, 1.0f)}));
    g.moving = c.inst.at + 0x420;
    g.moves = 1;  // once: the second try reads it whole
    CHECK(ask().status == KILN_CLIP_TIME_KNOWN);
    g.moves = 1000;
    CHECK(ask().status == KILN_CLIP_TIME_INSIDE_STEP);
}

// An evaluation is counted when it is over, but stamps the root as it begins: until then the numbers are half old, half new.
void while_it_is_evaluated() {
    fresh();
    Creature c = spawn(1, under_root({clip(2, 1.0f)}));
    put(c.state(2) + 0x18, 0.25f);
    put(c.state(1) + 4, 7u);  // begun, not counted yet
    KilnCreatureClipTime t = ask();
    CHECK(t.status == KILN_CLIP_TIME_INSIDE_STEP && t.share == 0 && t.length == 0 && t.node == 0 && t.flags == 0);
    // what it reads half way may not even fit together: that is no broken graph, and nothing to log
    put(c.def(2), 99u);
    g.logs.clear();
    CHECK(ask().status == KILN_CLIP_TIME_INSIDE_STEP && g.logs.empty());
    put(c.def(99), 2u);
    put(c.inst.at + 0x420, 8u);  // counted
    CHECK(near(ask().share, 0.25f));

    // it ends between the two tries
    put(c.state(1) + 4, 8u);
    g.moving = c.inst.at + 0x420;
    g.moves = 1;
    CHECK(near(ask().share, 0.25f));

    // it begins while the numbers are read, right after the clip's time
    g.begins_after = c.state(2) + 0x18;
    g.root_state = c.state(1);
    CHECK(ask().status == KILN_CLIP_TIME_INSIDE_STEP);

    // a graph whose two passes are both counted
    g.begins_after = nullptr;
    put(c.inst.at + 0x420, 11u);
    CHECK(near(ask().share, 0.25f));
}

void threads_and_sides() {
    fresh();
    Creature c = spawn(1, under_root({clip(2, 1.0f)}));
    put(c.state(2) + 0x18, 0.25f);
    g.tick = false;
    CHECK(ask(kBeast, KILN_ERR_WRONG_THREAD).status == KILN_CLIP_TIME_UNKNOWN);
    g.in_program = true;  // on a worker or on the tick thread: the world is in the middle of its step
    CHECK(ask().status == KILN_CLIP_TIME_INSIDE_STEP);
    g.tick = true;
    CHECK(ask().status == KILN_CLIP_TIME_INSIDE_STEP);
    g.in_program = false;
    CHECK(ask().status == KILN_CLIP_TIME_KNOWN);
    CHECK(ask_screen().status == KILN_CLIP_TIME_UNAVAILABLE);  // a server draws nothing

    // a hosting game: each world plays the creature on its own clock
    g.side = KILN_SIDE_CLIENT;
    CHECK(ask_screen().status == KILN_CLIP_TIME_NO_CREATURE);  // no client world yet
    Creature drawn = spawn(1, under_root({clip(2, 1.0f)}), kClientWorld);
    put(drawn.state(2) + 0x18, 0.75f);
    // its two worlds are stepped on two threads: each call answers on its own and nowhere else
    g.client_thread = false;
    CHECK(near(ask().share, 0.25f));
    ask_screen(kBeast, KILN_ERR_WRONG_THREAD);
    g.tick = false;
    g.client_thread = true;
    CHECK(near(ask_screen().share, 0.75f));
    CHECK(ask_screen(kBeast + 1).status == KILN_CLIP_TIME_NO_CREATURE);
    ask(kBeast, KILN_ERR_WRONG_THREAD);
    // a player who joined has no server world: one thread, and the screen's creature is there as well
    g.worlds.erase(kServerWorld);
    CHECK(near(ask_screen().share, 0.75f));
    g.in_program = true;
    CHECK(ask_screen().status == KILN_CLIP_TIME_INSIDE_STEP);
}

void a_build_that_is_not_known() {
    const auto set_up = [] {
        fresh();
        spawn(1, under_root({clip(2, 1.0f)}));
    };
    set_up();
    g.feature = false;  // sigdb's own row says why
    CHECK(ask().status == KILN_CLIP_TIME_UNAVAILABLE);
    CHECK(g.reports.empty());

    set_up();
    g.constants.erase("anim/instance.updates");
    CHECK(ask().status == KILN_CLIP_TIME_UNAVAILABLE);
    CHECK(g.reports.size() == 1 && g.reports[0].find("anim/instance.updates") != std::string::npos);
    CHECK(ask().status == KILN_CLIP_TIME_UNAVAILABLE && g.reports.size() == 1);  // read once

    set_up();  // the reflection and the code disagree
    g.fields[kNs + std::string("SampleAnimationClipNodeDefinition.animationDuration")] = 0x10;
    CHECK(ask().status == KILN_CLIP_TIME_UNAVAILABLE);
    CHECK(g.reports.size() == 1);

    set_up();  // a type the walk cannot do without
    g.enums.erase("StateMachine");
    CHECK(ask().status == KILN_CLIP_TIME_UNAVAILABLE);

    set_up();  // a type this build does not have cannot be in its graphs
    g.enums.erase("LayerBlend");
    CHECK(ask().status == KILN_CLIP_TIME_KNOWN);

    set_up();
    kcr::F.slots = false;
    CHECK(ask().status == KILN_CLIP_TIME_UNAVAILABLE);

    set_up();  // the entity map is not laid out as the graph's node map: its keys are not where they are looked for
    kcr::L.map_values = 0x48;
    CHECK(ask().status == KILN_CLIP_TIME_UNAVAILABLE);
    CHECK(g.reports.size() == 1 && g.reports[0].find("entity map") != std::string::npos);
}

}  // namespace

// ---------------------------------------------------------------------------------------------- the service's rest ----

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 0;
Layout L;
Fns fn;
Features F;
void logf(int, const char* fmt, ...) {
    char line[512];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(line, sizeof line, fmt, args);
    va_end(args);
    g.logs.emplace_back(line);
}
bool on_tick() { return g.tick; }
uintptr_t world() { return address_of(kServerWorld); }

bool seh_read(const void* p, void* out, size_t n) {
    ++g.reads;
    if (!p || !g.memory.readable(p, n)) return false;
    std::memcpy(out, p, n);
    if (p == g.moving && g.moves > 0) {
        --g.moves;
        uint32_t counter = 0;
        std::memcpy(&counter, p, 4);
        ++counter;
        std::memcpy(const_cast<void*>(p), &counter, 4);
    }
    if (p == g.begins_after) {
        uint32_t counter = 0;
        std::memcpy(&counter, g.worlds[kServerWorld].instances + 0x420, 4);
        put(g.root_state + 4, counter);
    }
    return true;
}
bool seh_component(uintptr_t w, uint32_t hash, uint32_t entity, void** out, uint32_t* size) {
    *out = nullptr;
    const Entity* e = entity_at(w, entity);
    if (!e) return false;
    const auto c = e->components.find(hash);
    if (c == e->components.end()) return false;
    *out = c->second.first;
    if (size) *size = c->second.second;
    return true;
}
bool seh_component_index(void* map, uint32_t hash, uint16_t* out) {
    *out = 0;
    for (const auto& [kind, w] : g.worlds)
        if (map == w.registry + kTemplateMap && hash == ecs_hash("AnimationGraphResourceComponent2")) {
            *out = kGraphType;
            return true;
        }
    return false;
}
// These two go through the game's own entity map find, which the gate lets through on the tick thread only: on the thread
// of a hosting player's screen they answer nothing.
bool seh_template_slot(uintptr_t w, uint32_t hash, uint32_t entity, void*** out) {
    *out = nullptr;
    const Entity* e = g.tick ? entity_at(w, entity) : nullptr;
    if (!e) return false;
    if (hash == ecs_hash("AnimationGraphResourceComponent2")) *out = reinterpret_cast<void**>(e->chunk + kColumn + 3 * 8);
    return true;
}
bool seh_record_template(uintptr_t w, uint32_t entity, uintptr_t* out) {
    *out = 1;
    return g.tick && entity_at(w, entity);
}
bool seh_type_by_hash(uint32_t hash, uintptr_t* out) {
    *out = 1;
    return hash == fnv1a("keen::anim_graph::runtime_graph::AnimationNodeType");
}
bool enum_value(uintptr_t, std::string_view name, int64_t* out) {
    const auto it = g.enums.find(std::string(name));
    if (it == g.enums.end()) return false;
    *out = it->second;
    return true;
}
bool type_info(std::string_view qname, TypeInfo* out, std::string* err) {
    const auto it = g.sizes.find(std::string(qname));
    if (it == g.sizes.end()) {
        *err = "missing type";
        return false;
    }
    out->qname = std::string(qname);
    out->size = it->second;
    out->record = 1;
    return true;
}
bool field_layout(const TypeInfo& t, std::string_view name, uint32_t* offset, uint32_t* size) {
    const auto it = g.fields.find(t.qname + "." + std::string(name));
    if (it == g.fields.end()) return false;
    *offset = it->second;
    *size = name == "animationGraph" ? 16 : 4;
    return true;
}
}  // namespace kcr

int main() {
    nothing_until_asked();
    clips();
    blends();
    the_way();
    damage();
    what_is_not_there();
    records();
    changed_while_read();
    while_it_is_evaluated();
    threads_and_sides();
    a_build_that_is_not_known();
    std::printf("anim_time: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
