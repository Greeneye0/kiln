// SPDX-License-Identifier: MIT
// A mod's body parts on the figure in the game's own character preview (preview_parts.cpp, preview_parts_core.h) in a
// made-up client laid out like the newest build (27410447): its AppearancePrefix takes the body from a preset record, leaves
// the eyebrows out and hides what worn items hide; its Update draws the records it is given. What is drawn beside the
// game's slots is body_places.cpp's part (body_places_stage_test.cpp) and only counted here.
#include <array>
#include <cstdio>
#include <cstring>
#include <map>
#include <set>
#include <string>
#include <vector>

#include "../owner_retire.h"
#include "body_places.h"
#include "game_functions/preview.g.h"
#include "preview_parts.h"
#include "seh.h"
#include "services/kiln_character_editor.h"
#include "services/kiln_types.h"

namespace gf = kiln::gate::functions;
using kpl::Guid;

static int failures = 0;
#define CHECK(c)                                                              \
    do {                                                                      \
        if (!(c)) {                                                           \
            std::printf("FAIL %s:%d (%s) %s\n", __FILE__, __LINE__, g_name, #c); \
            ++failures;                                                       \
        }                                                                     \
    } while (0)
static const char* g_name = "";

namespace kvis::seh {
bool copy_in(uintptr_t at, void* to, size_t n) { return at >= 0x10000 && std::memcpy(to, reinterpret_cast<const void*>(at), n); }
bool copy_out(uintptr_t at, const void* from, size_t n) { return at >= 0x10000 && std::memcpy(reinterpret_cast<void*>(at), from, n); }
bool run_guarded(void (*fn)(void*), void* context, Fault*) { return fn(context), true; }
}  // namespace kvis::seh

namespace {

constexpr uint32_t kStride = 0x58, kPresetStride = 0x214, kSelection = 0x30, kValid = 0x8d0;
constexpr uint32_t kHair = 1, kEyebrow = 2, kBeard = 3, kChest = 6, kTorso = 16;
constexpr uintptr_t kBarber = 0x1100, kCreator = 0x1200, kOwn = 0x1300, kJournal = 0x1400, kGame = 0x1800, kKiln = 0x9000;
constexpr uint32_t kGameItem = 100;  // + slot: what the preset wears
constexpr uint32_t kModHead = 1000, kModChest = 1001, kModBrow = 1002, kModHair = 1003, kCap = 1004, kGone = 9999;

struct Item {
    uint32_t model, hides;
};
std::map<uint32_t, Item> g_items;

Guid guid(uint32_t model) {
    uint8_t b[16]{};
    std::memcpy(b, &model, 4);
    return Guid::of(b);
}

// ---- what body_places.cpp does for it ----
struct Models {
    std::set<uint32_t> loaded;
    int held = 0;
    const void* acquire(const Guid& g) {
        ++held;
        uint8_t b[16];
        g.put(b);
        return new uint32_t(kpp::u32(b));
    }
    bool ready(const void* m, bool* bad) { return *bad = false, loaded.count(*static_cast<const uint32_t*>(m)) != 0; }
    void release(const void* m) { --held, delete static_cast<const uint32_t*>(m); }
} g_models;
std::set<uint32_t> g_lists;  // characters with parts in mods' places
struct Stage {
    int steps = 0, drops = 0;
    const void* scene = nullptr;
    const void* dropped_with = nullptr;
    kpl::PreviewFigure last;
    std::array<float, 4> turn{};
    kpl::PreviewMasks masks;
} g_stage;
std::map<std::string, uint32_t> g_rows;
}  // namespace

namespace kpl {
bool places_drawn() { return true; }
std::shared_ptr<const PreviewItems> preview_items(const void*, uint32_t, uint32_t) { return {}; }
bool preview_worn(uint32_t list) { return g_lists.count(list) != 0; }
uint64_t preview_sequence(uint32_t list) { return list; }
bool preview_model(const void*, uint32_t item, uint32_t, uint8_t model[16]) {
    if (!g_items.count(item)) return false;
    guid(g_items[item].model).put(model);
    return true;
}
bool preview_step(const PreviewFigure& f, kpp::Loads& loads, PreviewMasks* out) {
    ++g_stage.steps;
    g_stage.scene = f.scene;
    g_stage.last = f;
    std::memcpy(g_stage.turn.data(), &static_cast<const Transform*>(f.transform)->turn, 16);
    loads.step(g_models, [](const Guid&) {});
    *out = f.list ? g_stage.masks : PreviewMasks{};
    return true;
}
bool preview_drop(const void* scene, kpp::Loads& loads, bool replacing) {
    ++g_stage.drops;
    g_stage.dropped_with = scene;
    g_stage.scene = nullptr;
    loads.drop(g_models, replacing);
    return true;
}
bool preview_has() { return g_stage.scene != nullptr; }
uint32_t preview_gradient(const void*, uint32_t color) { return color * 10; }
}  // namespace kpl

namespace {

// ---- the game ----
struct Setup {
    uint8_t raw[24]{};
    Setup(uint32_t preset, uint32_t hair, uint32_t beard) {
        kpp::put(raw + 8, preset), kpp::put(raw + 0xc, hair), kpp::put(raw + 0x10, beard);
    }
};
struct Presets {
    struct {
        int32_t records;
        uint32_t count;
    } list{};
    alignas(16) std::array<uint8_t, kPresetStride * 2> all{};
    alignas(16) uint8_t registry[0x100]{};
} g_presets;
std::array<uint8_t, kSelection * 24> g_selections{};
uint8_t g_registry[16];  // of the items: only its address counts

bool prefix(void* out, void* mask, const void* setup_at, const void* selections, void*, void* registry) {
    const auto* setup = static_cast<const uint8_t*>(setup_at);
    auto* records = static_cast<uint8_t*>(out);
    const uint8_t* list = nullptr;
    std::memcpy(&list, static_cast<uint8_t*>(registry) + 0x20, 8);
    int32_t from = 0;
    std::memcpy(&from, list, 4);
    const uint8_t* preset = nullptr;
    for (uint32_t i = 0; i < kpp::u32(list + 4) && !preset; ++i)
        if (kpp::u32(list + from + i * kPresetStride + 0x1a8) == kpp::u32(setup + 8)) preset = list + from + i * kPresetStride;
    uint32_t items[24]{}, hidden = 0;
    for (uint32_t s = 0; s < 24; ++s) {
        if (s >= 15) items[s] = kpp::u32(static_cast<const uint8_t*>(selections) + s * kSelection + 8);
        else if (!preset || s == kEyebrow) continue;
        else if (s == 0) items[s] = kpp::u32(preset + 0x1c8);
        else if (s == kHair) items[s] = kpp::u32(setup + 0xc);
        else if (s == kBeard) items[s] = kpp::u32(setup + 0x10);
        else items[s] = kpp::u32(preset + 0x1d0 + (s - 3) * 4);
        if (g_items.count(items[s])) hidden |= g_items[items[s]].hides;
    }
    std::memset(records, 0, kStride * 24);
    for (uint32_t s = 0; s < 24; ++s) {
        if (!g_items.count(items[s]) || (hidden >> s & 1u)) continue;
        guid(g_items[items[s]].model).put(records + s * kStride);
        for (uint32_t c = 0; c < 3; ++c) kpp::put(records + s * kStride + 0x48 + c * 4, 70 + c);
        records[s * kStride + 0x54] = 1;
    }
    if (mask) std::memset(mask, 0, 4);
    return true;
}

// ---- the core ----
struct Sub {
    KilnHandle handle;
    KilnGameFuncSubDesc desc;
    KilnGameFuncFn fn;
    void* user;
};
std::vector<Sub> g_subs;
KilnHandle g_next = 1;
int g_refused = 0;  // subscriptions to refuse
KilnApi g_api{};
KilnGateFunctionsApi g_gate{};
KilnTypesApi g_types{};
KilnCapsApi g_caps{};
KilnCharacterEditorApi g_editor{};
KilnCharEditorState g_open{};  // what the game has open
std::map<std::string, int64_t> g_constants;

std::string text(KilnStr s) { return {s.ptr, s.len}; }

struct Type {
    std::string name;
    uint32_t size;
    uint8_t kind;
};
Type g_type[] = {{"keen::ItemInstanceInfo", 48, KILN_TYPE_STRUCT}, {"keen::ecs::CharacterSetup", 24, KILN_TYPE_STRUCT},
                 {"keen::VisualEquippedItems", 1, KILN_TYPE_ENUM}, {"uint32", 4, 0}};

void core() {
    for (const auto& [name, value] : std::initializer_list<std::pair<const char*, int64_t>>{
#include "preview_parts_constants.inc"
         })
        g_constants[name] = value;
    g_gate.header = {sizeof g_gate, KILN_GATE_FUNCTIONS_VERSION};
    g_gate.state = [](uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    g_gate.subscribe = [](KilnOwner, const KilnGameFuncSubDesc* d, KilnGameFuncFn fn, void* user, KilnHandle* out) -> KilnResult {
        if (g_refused) return --g_refused, KILN_ERR_UNAVAILABLE;
        g_subs.push_back({g_next, *d, fn, user});
        return *out = g_next++, KILN_OK;
    };
    g_gate.unsubscribe = [](KilnHandle h) -> KilnResult {
        for (auto it = g_subs.begin(); it != g_subs.end(); ++it)
            if (it->handle == h) {
                if (it->desc.destroy_user) it->desc.destroy_user(it->user);
                g_subs.erase(it);
                return KILN_OK;
            }
        return KILN_ERR_NOT_FOUND;
    };
    const auto original = [](KilnOwner, uint32_t id, KilnCallFrame* f, int32_t, uint32_t flags) -> KilnResult {
        CHECK(id == gf::preview::appearancePrefix::kStableId && flags == KILN_GF_CALL_EX_BYPASS_ALL);
        f->rax = prefix(reinterpret_cast<void*>(f->gpr[0]), reinterpret_cast<void*>(f->gpr[1]), reinterpret_cast<void*>(f->gpr[2]),
                        reinterpret_cast<void*>(f->gpr[3]), reinterpret_cast<void*>(f->stack[0]), reinterpret_cast<void*>(f->stack[1]));
        return KILN_OK;
    };
    g_gate.call_ex = original;
    g_types.header = {sizeof g_types, KILN_TYPES_VERSION};
    g_types.type_by_name = [](KilnStr name) -> const KilnType* {
        for (const Type& t : g_type)
            if (t.name == text(name)) return reinterpret_cast<const KilnType*>(&t);
        return nullptr;
    };
    g_types.type_info = [](const KilnType* at, KilnTypeInfo* out) -> KilnResult {
        const auto& t = *reinterpret_cast<const Type*>(at);
        out->type_size = t.size, out->kind = t.kind, out->field_count = 1;
        return KILN_OK;
    };
    g_types.type_field = [](const KilnType*, uint32_t, KilnTypeField* out) -> KilnResult {
        *out = {{"itemId", 6}, reinterpret_cast<const KilnType*>(&g_type[3]), 8};
        return KILN_OK;
    };
    g_types.type_enum = [](const KilnType*, uint32_t, KilnStr* name, int64_t* value) -> KilnResult {
        *name = {"BodyPart_EyeBrow", 16}, *value = kEyebrow;
        return KILN_OK;
    };
    g_caps.header = {sizeof g_caps, KILN_CAPS_VERSION};
    g_caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t, KilnStr why) -> KilnResult {
        if (state != KILN_CAP_AVAILABLE) std::printf("%s: %s\n", text(name).c_str(), text(why).c_str());
        return g_rows[text(name)] = state, KILN_OK;
    };
    g_caps.find = [](KilnStr, KilnCapRow*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    g_api.size = sizeof g_api;
    g_api.abi_version = KILN_ABI_VERSION;
    g_api.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
    g_api.feature = [](KilnStr) { return true; };
    g_api.log = [](KilnOwner, int, KilnStr) {};
    g_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const auto it = g_constants.find(text(name));
        if (it == g_constants.end()) return std::printf("no constant %s\n", text(name).c_str()), KILN_ERR_NOT_FOUND;
        return *out = it->second, KILN_OK;
    };
    g_api.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const std::string n = text(name);
        *out = n == "ui/BarberAppearancePrefixRet" ? kBarber : n == "ui/CharSelAppearancePrefixRet" ? kCreator : kOwn;
        return KILN_OK;
    };
    g_editor.header = {sizeof g_editor, KILN_CHARACTER_EDITOR_VERSION};
    g_editor.state = [](KilnCharEditorState* s) -> KilnResult { return *s = g_open, KILN_OK; };
    g_api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string n = text(name);
        if (n == KILN_CHARACTER_EDITOR_SERVICE) return &g_editor;
        return n == KILN_TYPES_SERVICE ? static_cast<const void*>(&g_types) : n == KILN_GATE_FUNCTIONS_SERVICE ? &g_gate : nullptr;
    };
    (void)gf::bind_from(&g_api);

    int32_t from = static_cast<int32_t>(g_presets.all.data() - reinterpret_cast<uint8_t*>(&g_presets.list));
    g_presets.list = {from, 2};
    const void* list = &g_presets.list;
    std::memcpy(g_presets.registry + 0x20, &list, 8);
    for (uint32_t p = 0; p < 2; ++p) {
        uint8_t* r = g_presets.all.data() + p * kPresetStride;
        kpp::put(r + 0x1a8, 50 + p);
        for (uint32_t s = 0; s < 15; ++s)
            if (s != kEyebrow && s != kBeard) kpp::put(r + (s == 0 ? 0x1c8 : s == kHair ? 0x1cc : 0x1d0 + (s - 3) * 4), kGameItem + s);
    }
    for (uint32_t s = 0; s < 15; ++s) g_items[kGameItem + s] = {500 + s, 0};
    g_items[kModHead] = {900, 0};
    g_items[kModChest] = {901, 0};
    g_items[kModBrow] = {902, 0};
    g_items[kModHair] = {903, 0};
    g_items[kCap] = {904, 1u << kHair};
}

void around(uint32_t id, uint32_t phase, KilnCallFrame& frame, uintptr_t caller) {
    KilnGameFuncCall call{};
    call.size = sizeof call, call.func_id = id, call.frame = &frame, call.caller = caller;
    const std::vector<Sub> now = g_subs;
    for (const Sub& s : now)
        if (s.desc.func_id == id && s.desc.phase == phase) s.fn(&call, s.user);
}

struct Preview {
    alignas(16) std::array<uint8_t, 0x800> object{};
    alignas(16) std::array<uint8_t, 0x8e0> options{};
    std::array<uint8_t, 0x2c + kStride * 24> entry{};  // the creator's: slot at 0x18, records at 0x2c
    int scene = 0;
    uint32_t drawn_hide = 0, drawn_blend = 0;
    Preview() {
        const void* s = &scene;
        std::memcpy(object.data() + 0x20, &s, 8);
        const uint32_t pose = 77;
        std::memcpy(object.data() + 0xf8, &pose, 4);
    }
    uint8_t* records() { return entry.data() + 0x2c; }
    uint32_t model(uint32_t slot) { return kpp::u32(records() + slot * kStride); }
    void fill(uintptr_t caller, const Setup& setup, uint16_t save_slot = 0) {
        std::memcpy(entry.data() + 0x18, &save_slot, 2);
        const Setup before = setup;
        uint32_t mask = 0;
        uint64_t stack[2] = {reinterpret_cast<uintptr_t>(g_registry), reinterpret_cast<uintptr_t>(g_presets.registry)};
        KilnCallFrame f{};
        f.gpr[0] = reinterpret_cast<uintptr_t>(records()), f.gpr[1] = reinterpret_cast<uintptr_t>(&mask);
        f.gpr[2] = reinterpret_cast<uintptr_t>(&setup), f.gpr[3] = reinterpret_cast<uintptr_t>(g_selections.data());
        f.stack = stack;
        constexpr uint32_t id = gf::preview::appearancePrefix::kStableId;
        around(id, KILN_GF_PHASE_BEFORE, f, caller);
        f.rax = prefix(reinterpret_cast<void*>(f.gpr[0]), reinterpret_cast<void*>(f.gpr[1]), reinterpret_cast<void*>(f.gpr[2]),
                       reinterpret_cast<void*>(f.gpr[3]), reinterpret_cast<void*>(stack[0]), reinterpret_cast<void*>(stack[1]));
        around(id, KILN_GF_PHASE_AFTER, f, caller);
        CHECK(std::memcmp(&before, &setup, sizeof setup) == 0);  // the game's own setup is never written
    }
    void update(uintptr_t caller = kGame, bool valid = true, float turn = 0) {
        std::memcpy(options.data(), records(), kStride * 24);
        options[kValid] = valid;
        const auto option = [&](const char* name) { return options.data() + g_constants[name] - g_constants["preview/update.options"]; };
        std::memset(option("preview/update.hide"), 0, 4);
        std::memset(option("preview/update.blend"), 0, 4);
        std::memcpy(option("preview/update.turn"), &turn, 4);
        kpp::put(option("preview/update.hair_color"), 5);
        kpp::put(option("preview/update.beard_color"), 6);
        const auto kept = options;
        KilnCallFrame f{};
        f.gpr[0] = reinterpret_cast<uintptr_t>(object.data()), f.gpr[1] = reinterpret_cast<uintptr_t>(options.data());
        constexpr uint32_t id = gf::preview::update::kStableId;
        around(id, KILN_GF_PHASE_BEFORE, f, caller);
        const auto* in = reinterpret_cast<const uint8_t*>(f.gpr[1]);
        drawn_hide = kpp::u32(in + (option("preview/update.hide") - options.data()));
        drawn_blend = kpp::u32(in + (option("preview/update.blend") - options.data()));
        for (uint32_t s = 0; s < 24; ++s) {
            std::memcpy(object.data() + 0x102 - 6 + s * 0x28, in + s * kStride, 16);
            kpp::put(object.data() + 0x102 + 0xa + s * 0x28, kpp::u32(in + s * kStride) ? 200 + s : 0);
        }
        f.gpr[1] = reinterpret_cast<uintptr_t>(options.data());
        around(id, KILN_GF_PHASE_AFTER, f, caller);
        CHECK(kept == options);
    }
    void frame(uintptr_t caller, const Setup& setup, uint16_t save_slot = 0) { fill(caller, setup, save_slot), update(); }
};

std::map<uint32_t, std::array<kpp::Worn, 15>> g_worn;  // characters' overrides
int g_asked = 0;

constexpr KilnOwner kOwner = 7;
KilnResult put_on(uint32_t kind, uint32_t entity, std::vector<KilnVisualsFigurePart> rows, bool replace, uint32_t save_slot = KILN_VISUALS_FIGURE_BARBER,
                  uint32_t list = 0, uint32_t* left = nullptr) {
    const bool barber = save_slot == KILN_VISUALS_FIGURE_BARBER;
    g_open.mode = kind != KILN_VISUALS_FIGURE_EDITOR ? KILN_CHAR_EDITOR_MODE_NONE : barber ? KILN_CHAR_EDITOR_MODE_BARBER : KILN_CHAR_EDITOR_MODE_CREATOR;
    g_open.slot = static_cast<uint16_t>(barber ? 0 : save_slot);
    KilnVisualsFigure f{sizeof f, kind, replace ? uint32_t{KILN_VISUALS_FIGURE_ROWS} : 0u, entity, list, save_slot,
                        static_cast<uint32_t>(rows.size()), 0, rows.data()};
    return kpp::figure(kOwner, &f, left);
}
// The figure goes back to the game's, and nothing of Kiln's stays.
void all_off(Preview& p) {
    uint32_t left = 9;
    CHECK(kpp::figure(kOwner, nullptr, &left) == KILN_OK);
    p.fill(kBarber, Setup(50, 0, 0));
    p.update();
    CHECK(p.model(0) == 500 && g_models.held == 0);
    CHECK(kpp::figure(kOwner, nullptr, &left) == KILN_OK && left == 0 && g_subs.empty());
}

void scenario(const char* name, void (*run)()) {
    g_name = name;
    g_stage = {};
    g_lists.clear();
    g_worn.clear();
    g_selections.fill(0);
    g_models.loaded = {900, 901, 902, 903, 904};
    run();
}

void nobody_uses_it() {
    CHECK(g_subs.empty());
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {}, false) == KILN_OK && g_subs.empty());
    g_asked = 0;
    CHECK(put_on(KILN_VISUALS_FIGURE_NONE, 0, {}, false) == KILN_OK && g_subs.empty() && !g_asked);
    g_worn[12][kChest] = {true, kModChest, false};
    CHECK(put_on(KILN_VISUALS_FIGURE_OWN, 12, {}, false) == KILN_OK && g_subs.size() == 5);
    g_worn.clear();
    kpp::parts_sync();
    CHECK(g_subs.empty());
}

void the_draft_in_the_barber() {
    Preview p;
    g_models.loaded.clear();
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {{KILN_VISUAL_BODY_HEAD, kModHead}, {KILN_VISUAL_BODY_CHEST, kModChest}}, true) == KILN_OK);
    CHECK(kpp::parts_items());
    const Setup setup(50, 0, 0);
    p.frame(kBarber, setup);
    CHECK(p.model(0) == 500 && p.model(kChest) == 506);  // not loaded: the game's own
    p.frame(kBarber, setup);
    CHECK(p.model(0) == 500 && g_models.held == 2);
    g_models.loaded = {900};
    p.update();
    p.frame(kBarber, setup);
    CHECK(p.model(0) == 900 && p.model(kChest) == 506 && p.model(5) == 505);
    g_models.loaded = {900, 901};
    p.update();
    p.frame(kBarber, setup);
    CHECK(p.model(0) == 900 && p.model(kChest) == 901);
    p.fill(kJournal, setup);
    CHECK(p.model(0) == 500);  // another figure
    p.fill(kCreator, setup, 3);
    CHECK(p.model(0) == 500);
    p.fill(kBarber, setup);
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {{KILN_VISUAL_BODY_HEAD, 0}, {KILN_VISUAL_BODY_CHEST, kGone}}, true) == KILN_OK);
    p.frame(kBarber, setup);
    CHECK(p.model(0) == 0 && p.model(kChest) == 506);  // hidden, and an item the game has not
    all_off(p);
}

void hair_beard_and_what_is_worn() {
    Preview p;
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {{KILN_VISUAL_HAIR, kModHair}, {KILN_VISUAL_BODY_EYEBROW, kModBrow}}, true) == KILN_OK);
    const Setup setup(51, kGameItem + 1, 0);
    p.frame(kBarber, setup), p.frame(kBarber, setup), p.frame(kBarber, setup);
    CHECK(p.model(kHair) == 903 && p.model(kEyebrow) == 902);
    CHECK(p.records()[kEyebrow * kStride + 0x54] == 1 && kpp::u32(p.records() + kEyebrow * kStride + 0x4c) == 71);
    kpp::put(g_selections.data() + kTorso * kSelection + 8, kCap);  // a cap over the hair
    p.frame(kBarber, setup);
    CHECK(p.model(kHair) == 0 && p.model(kTorso) == 904 && g_stage.last.worn_hide == 1u << kHair);
    g_selections.fill(0);
    g_items[kGameItem + kHair].hides = 1u << kChest;
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {{KILN_VISUAL_HAIR, 0}}, true) == KILN_OK);
    p.frame(kBarber, setup);  // the setup is present, its zero means no hair, not the preset's hairstyle
    CHECK(p.model(kHair) == 0 && !g_stage.last.worn_hide);
    g_items[kGameItem + kHair].hides = 0;
    all_off(p);
}

void the_characters_own_look() {
    Preview p;
    g_worn[12][0] = {true, kModHead, false};
    g_worn[12][kHair] = {true, kModHair, false};
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {}, false) == KILN_OK);
    const Setup setup(50, kGameItem + 1, 0);
    p.frame(kBarber, setup), p.frame(kBarber, setup), p.frame(kBarber, setup);
    CHECK(p.model(0) == 900 && p.model(kHair) == 903);
    CHECK(put_on(KILN_VISUALS_FIGURE_OWN, 12, {}, false) == KILN_OK);
    p.frame(kOwn, setup), p.frame(kOwn, setup);
    CHECK(p.model(0) == 900);
    p.fill(kBarber, setup);
    CHECK(p.model(0) == 500);
    all_off(p);
}

void the_creators_slot() {
    Preview p;
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 0, {{KILN_VISUAL_BODY_HEAD, kModHead}}, true, 2) == KILN_OK);
    const Setup setup(50, 0, 0);
    for (int i = 0; i < 3; ++i) p.frame(kCreator, setup, 2);
    CHECK(p.model(0) == 900);
    p.fill(kCreator, setup, 1);
    CHECK(p.model(0) == 500);
    p.fill(kBarber, setup);
    CHECK(p.model(0) == 500);
    p.fill(kCreator, Setup(99, 0, 0), 2);  // a preset the game does not have
    CHECK(p.model(0) == 0);
    all_off(p);
}

void parts_in_mods_places() {
    Preview p, other;
    g_lists = {12};
    g_stage.masks = {1u << kChest, 4};
    CHECK(put_on(KILN_VISUALS_FIGURE_OWN, 12, {}, false, 0, 12) == KILN_OK && g_subs.size() == 5);
    const Setup setup(50, 0, 0);
    p.fill(kOwn, setup);
    p.update(kGame, true, 1.0f);
    CHECK(g_stage.steps == 1 && g_stage.scene == &p.scene && p.drawn_hide == 0);
    CHECK(g_stage.last.pose == 77 && g_stage.last.handles[kChest] == 200 + kChest && g_stage.last.colors[1] == 71);
    CHECK(g_stage.last.hair_gradient == 50 && g_stage.last.beard_gradient == 60);
    CHECK(g_stage.turn[1] < -.479f && g_stage.turn[1] > -.480f && g_stage.turn[3] > .877f);
    p.update();
    CHECK(p.drawn_hide == 1u << kChest && p.drawn_blend == 4 && g_stage.last.hide == 0 && g_stage.last.blend == 0);
    const int steps = g_stage.steps;
    p.update(kKiln);  // a preview of a mod's own window
    CHECK(g_stage.steps == steps && p.drawn_hide == 0);
    g_items[kGameItem + 5].model = 700;  // somebody else's figure in another preview
    other.fill(kJournal, setup);
    g_items[kGameItem + 5].model = 505;
    other.update();
    CHECK(g_stage.steps == steps && other.drawn_hide == 0 && g_stage.scene == &p.scene);
    // the same preview now shows somebody who looks the same: off at once
    other.fill(kJournal, setup);
    CHECK(other.model(0) == p.model(0) && other.model(5) == p.model(5));
    std::memcpy(p.entry.data(), other.entry.data(), p.entry.size());
    p.update();
    CHECK(g_stage.drops == 1 && !g_stage.scene && g_stage.steps == steps && p.drawn_hide == 0);
    p.fill(kOwn, setup), p.update();
    CHECK(g_stage.scene == &p.scene);
    p.update(kGame, false);  // the game empties the preview
    CHECK(!g_stage.scene && g_stage.drops == 2);
    p.update();
    for (int i = 0; i < 20; ++i) {  // two pages with the same character: the figure doesn't jump between them
        p.fill(kOwn, setup), other.fill(kOwn, setup);
        p.update(), other.update();
        CHECK(g_stage.scene == &p.scene && other.drawn_hide == 0);
    }
    CHECK(g_stage.drops == 2);
    for (int i = 0; i < 9; ++i) other.update();  // the page is built anew, without a word about the old one
    CHECK(g_stage.scene == &other.scene && g_stage.drops == 3);
    CHECK(g_stage.dropped_with == &other.scene);  // the old page and its scene can already be dead
    g_open.mode = KILN_CHAR_EDITOR_MODE_BARBER;  // open already, and managed code hasn't said yet what is worn there
    other.update();
    CHECK(!g_stage.scene && g_stage.drops == 4);
    g_open.mode = KILN_CHAR_EDITOR_MODE_NONE;
    other.update();
    CHECK(g_stage.scene == &other.scene);
    g_lists.clear();
    kpp::parts_sync();
    CHECK(g_subs.size() == 2);  // only what takes it off again
    other.update();
    CHECK(!g_stage.scene && g_stage.drops == 5);
    kpp::parts_sync();
    CHECK(g_subs.empty());
}

void emptied_or_rebuilt() {
    Preview p, replacement;
    const Setup setup(50, 0, 0);
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {{KILN_VISUAL_BODY_HEAD, kModHead}}, true) == KILN_OK);
    p.fill(kBarber, setup);  // a request but never a valid update
    CHECK(kpp::figure(kOwner, nullptr, nullptr) == KILN_OK);
    p.update(kGame, false);
    kpp::parts_sync();
    CHECK(g_subs.empty());
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {{KILN_VISUAL_BODY_HEAD, kModHead}}, true) == KILN_OK);
    p.frame(kBarber, setup);
    CHECK(g_models.held == 1);
    CHECK(kpp::figure(kOwner, nullptr, nullptr) == KILN_OK);
    for (int i = 0; i < 9; ++i) replacement.update();
    kpp::parts_sync();
    CHECK(g_subs.empty() && !g_models.held && g_stage.dropped_with == &replacement.scene);
    all_off(p);
}

// The list of characters: each is filled by the same call, and two of them look the same.
void twins_in_the_creator() {
    Preview shared;
    g_lists = {12};
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 0, {}, true, 2, 12) == KILN_OK);
    const Setup setup(50, 0, 0);
    shared.frame(kCreator, setup, 2);
    CHECK(g_stage.scene == &shared.scene && g_stage.steps == 1);
    shared.frame(kCreator, setup, 1);  // the same preview, the twin
    CHECK(!g_stage.scene && g_stage.steps == 1);
    shared.fill(kCreator, setup, 2);
    g_open.slot = 1;  // another slot is open since
    shared.update();
    CHECK(!g_stage.scene && g_stage.steps == 1);
    CHECK(kpp::figure(kOwner, nullptr, nullptr) == KILN_OK && g_subs.empty());
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 0, {}, true, 2, 12) == KILN_OK);
    shared.update();  // marked before the links went out: anybody's by now
    CHECK(!g_stage.scene && g_stage.steps == 1);
    shared.frame(kCreator, setup, 2);
    CHECK(g_stage.scene == &shared.scene);
    all_off(shared);
}

void another_caller() {
    Preview p;
    g_lists = {12};
    CHECK(put_on(KILN_VISUALS_FIGURE_OWN, 12, {}, false, 0, 12) == KILN_OK);
    KilnVisualsFigure f{sizeof f, KILN_VISUALS_FIGURE_OWN, 0, 12, 12, 0, 0, 0, nullptr};
    CHECK(kpp::figure(kOwner + 1, &f, nullptr) == KILN_OK);
    CHECK(kpp::figure(kOwner, nullptr, nullptr) == KILN_OK);
    p.frame(kOwn, Setup(50, 0, 0));
    CHECK(g_stage.last.list == 12 && g_subs.size() == 5);
    kpp::parts_retire(kOwner + 1);
    all_off(p);
}

void change_under_update() {
    Preview p;
    const Setup setup(50, 0, 0);
    g_lists = {12, 13};
    g_stage.masks = {1u << kChest, 4};
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 0, {}, true, 2, 12) == KILN_OK);
    p.frame(kCreator, setup, 2);
    CHECK(g_stage.steps == 1);
    // The other slot was selected and filled before the next update. Same object, pose and base models.
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 0, {}, true, 1, 13) == KILN_OK);
    p.frame(kCreator, setup, 1);
    CHECK(!p.drawn_hide && !p.drawn_blend && g_stage.drops == 1);
    CHECK(g_stage.last.list == 13 && g_stage.last.sequence == 13);
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uintptr_t>(p.object.data());
    frame.gpr[1] = reinterpret_cast<uintptr_t>(p.options.data());
    constexpr uint32_t id = gf::preview::update::kStableId;
    around(id, KILN_GF_PHASE_BEFORE, frame, kGame);
    const int steps = g_stage.steps;
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 0, {}, true, 2, 12) == KILN_OK);
    around(id, KILN_GF_PHASE_AFTER, frame, kGame);
    CHECK(g_stage.steps == steps);  // slot 2's list must not be put on slot 1's pose
    all_off(p);
}

void owners() {
    Preview p;
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {{99, 1}}, true) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(put_on(5, 12, {}, true) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {{KILN_VISUAL_BODY_HEAD, kModHead}}, true) == KILN_OK);
    for (int i = 0; i < 3; ++i) p.frame(kBarber, Setup(50, 0, 0));
    CHECK(p.model(0) == 900 && g_models.held == 1);
    kpp::parts_retire(kOwner + 1);
    CHECK(g_subs.size() == 5);
    kiln::retire::mark(kOwner);
    kpp::parts_retire(kOwner);
    CHECK(g_subs.size() == 2);
    p.frame(kBarber, Setup(50, 0, 0));
    CHECK(p.model(0) == 500 && g_models.held == 0);
    kpp::parts_sync();
    CHECK(g_subs.empty());
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {{KILN_VISUAL_BODY_HEAD, kModHead}}, true) == KILN_ERR_REVOKED);
}

void a_link_faulted() {
    Preview p;
    CHECK(put_on(KILN_VISUALS_FIGURE_EDITOR, 12, {{KILN_VISUAL_BODY_HEAD, kModHead}}, true) == KILN_OK);
    p.frame(kBarber, Setup(50, 0, 0));
    CHECK(g_models.held == 1);
    const uint32_t id = std::string(g_name) == "update" ? gf::preview::update::kStableId : gf::preview::appearancePrefix::kStableId;
    // The core disables all the service's links on that function. They get no more calls.
    for (auto& s : g_subs)
        if (s.desc.func_id == id) {
            s.desc.func_id = 0;
            s.desc.on_disabled(s.handle, s.user);
        }
    kpp::parts_sync();
    p.update();
    kpp::parts_sync();
    CHECK(!g_models.held && g_subs.empty() && !kpp::parts_items());
    CHECK(kpp::figure(kOwner, nullptr, nullptr) == KILN_OK);
}

void a_link_refused() {
    g_refused = 1;
    KilnVisualsFigurePart row{KILN_VISUAL_BODY_HEAD, kModHead};
    KilnVisualsFigure f{sizeof f, KILN_VISUALS_FIGURE_EDITOR, KILN_VISUALS_FIGURE_ROWS, 12, 0, KILN_VISUALS_FIGURE_BARBER, 1, 0, &row};
    CHECK(kpp::figure(kOwner + 2, &f, nullptr) == KILN_OK);
    CHECK(g_subs.empty() && g_rows["visuals.preview_parts"] == KILN_CAP_UNAVAILABLE);
    CHECK(kpp::figure(kOwner + 2, &f, nullptr) == KILN_ERR_UNAVAILABLE);
    CHECK(kpp::figure(kOwner + 2, nullptr, nullptr) == KILN_OK);
}

void models_not_asked_for_go() {
    kpp::Loads loads;
    Models game;
    int failed = 0;
    game.loaded = {900};
    const auto step = [&] { loads.step(game, [&](const Guid&) { ++failed; }); };
    CHECK(!loads.want(guid(900)));
    step();
    CHECK(loads.want(guid(900)) && game.held == 1);
    for (int i = 0; i < 29; ++i) step();
    CHECK(loads.any());
    for (int i = 0; i < 3; ++i) step();
    CHECK(!loads.any() && game.held == 0 && !failed);
}

}  // namespace

int main(int argc, char** argv) {
    core();
    if (argc == 1) {
        const auto reject = [](const char* field, int64_t invalid) {
            const auto saved = g_constants.at(field);
            g_constants[field] = invalid;
            kpp::parts_ready(&g_api, 1, &g_caps, {}, nullptr);
            CHECK(g_rows["visuals.preview_parts"] == KILN_CAP_UNAVAILABLE);
            g_constants[field] = saved;
        };
        reject("preview/play.prefix_bytes", g_constants.at("preview/play.prefix_bytes") - 1);
        reject("preview/selection.stride", 3);
        reject("ui/selection_preview.slot", g_constants.at("ui/selection_preview.records") - 1);
    }
    kpp::parts_ready(&g_api, 1, &g_caps,
                     {[](uint32_t v, uint32_t* slot) {
                          if (v == KILN_VISUAL_HAIR) *slot = kHair;
                          else if (v == KILN_VISUAL_BEARD) *slot = kBeard;
                          else if (v == KILN_VISUAL_BODY_HEAD) *slot = 0;
                          else if (v == KILN_VISUAL_BODY_EYEBROW) *slot = kEyebrow;
                          else if (v == KILN_VISUAL_BODY_CHEST) *slot = kChest;
                          else return false;
                          return true;
                      },
                      [](uint32_t entity, kpp::Outfit& out) {
                          ++g_asked;
                          if (!g_worn.count(entity)) return false;
                          std::memcpy(out, g_worn[entity].data(), sizeof out);
                          return true;
                      },
                      [](uint32_t item, const void*) { return g_items.count(item) ? g_items[item].hides : 0u; },
                      [](uint32_t item, const void*) { return g_items.count(item) != 0; }},
                     nullptr);
    CHECK(g_rows["visuals.preview_parts"] == KILN_CAP_AVAILABLE);
    if (argc > 1) {
        scenario(argv[1], a_link_faulted);
        kpp::parts_unload();
        std::printf("preview_parts_test %s fault: %s\n", argv[1], failures ? "FAIL" : "PASS");
        return failures != 0;
    }
    scenario("nobody uses it", nobody_uses_it);
    scenario("the draft in the barber", the_draft_in_the_barber);
    scenario("hair, beard and what is worn", hair_beard_and_what_is_worn);
    scenario("the character's own look", the_characters_own_look);
    scenario("the creator's slot", the_creators_slot);
    scenario("parts in mods' places", parts_in_mods_places);
    scenario("emptied or rebuilt", emptied_or_rebuilt);
    scenario("twins in the creator", twins_in_the_creator);
    scenario("another caller", another_caller);
    scenario("change under update", change_under_update);
    scenario("owners", owners);
    scenario("a link refused", a_link_refused);
    scenario("models not asked for go", models_not_asked_for_go);
    kpp::parts_unload();
    std::printf("preview_parts_test: %s\n", failures ? "FAIL" : "PASS");
    return failures != 0;
}
