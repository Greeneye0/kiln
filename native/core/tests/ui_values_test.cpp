// SPDX-License-Identifier: MIT
// Host tests of kiln.ui.values (src/services/ui_values*.cpp, abi/services/kiln_ui_values.h): the registry (quotas,
// order, queued add/remove, retired owners, faults), the text store (budgets, rate, UTF-8, dedupe, lifetime) and the
// value chain; the detail and slot bars against fake descriptors; the player-UI update (HUD pairs, the held item, the
// pre-provider stage) against fake play data and a scripted update; kiln.ui.confirm's questions in the game's confirmation
// dialog (ui_native_confirm_test.inc); kiln.ui.entityscreens' game screens about an entity
// (ui_native_entity_screens_test.inc) and their navigation sessions (ui_native_entity_nav_test.inc); kiln.ui.screenrows'
// mod rows on the game's own screens (ui_native_screenrows_test.inc). The service's environment (owners, kiln.caps,
// kiln.client, kiln.hooks, game memory) is the fake below; "game memory" is this process's memory. Run by
// test-ui-values.sh (ASan/UBSan, host compiler, no Wine).
#include <cmath>
#include <cstdio>
#include <deque>
#include <cstring>
#include <functional>
#include <map>
#include <set>
#include <stdexcept>
#include <string>
#include <thread>
#include <tuple>
#include <vector>

#include "../src/gate_schema.g.h"
#include "../src/services/ui_gate_actions.h"
#include "../src/services/ui_values.cpp"
#include "../src/services/ui_values_text.cpp"
#include "../src/services/ui_values_bars.cpp"
#include "../src/services/ui_values_update.cpp"
#include "../src/services/ui_values_changes.cpp"
#include "../src/services/ui_values_slots.cpp"
#include "../src/services/ui_values_gemforge.cpp"
#include "../src/services/ui_values_sockets.cpp"
#include "../src/services/ui_values_sources.cpp"
#include "../src/services/ui_values_lines.cpp"
#include "../src/services/ui_values_tooltip.cpp"
#include "../src/services/ui_values_inventory.cpp"
#include "../src/services/ui_item_detail.cpp"
#include "../src/services/ui_native_tints.cpp"
#include "../src/services/ui_native_chest.cpp"
#include "../src/services/ui_native_hudline.cpp"
#include "../src/services/ui_native_confirm.cpp"
#include "../src/services/ui_native_entity_screens.cpp"
#include "../src/services/ui_native_screenrows.cpp"
#include "../src/services/ui_native_entity_nav.cpp"
#include "../src/services/ui_native_damagenumbers.cpp"
#include "../src/services/ui_native_enemybars.cpp"
#include "../src/services/ui_native_playerbars.cpp"
#include "../../services/items/scale_logic.h"  // kiln.items' rounding: the tooltip values must round as the server does

// kiln.map v2 lives in ui_map.cpp (tested by test-ui-map.sh); this build leaves it out, so a retired owner's map
// requests have nothing to end here.
namespace kiln::uivalues {
void map_owner_retired(KilnOwner) {}
}  // namespace kiln::uivalues

using namespace kiln::uivalues;

static int g_fail = 0;
#define CHECK(cond, ...)                      \
    do {                                      \
        if (cond) {                           \
            std::printf("PASS " __VA_ARGS__); \
        } else {                              \
            std::printf("FAIL " __VA_ARGS__); \
            ++g_fail;                         \
        }                                     \
        std::printf("\n");                    \
    } while (0)

// ---- the fake environment ----
namespace fake {
std::map<KilnOwner, std::string> owners;
std::set<KilnOwner> alive;
uint64_t version = 1;
double clock_ms = 1000;
uint64_t ticks = 5000;
bool client_side = true;
bool layout_supported = true;
std::set<std::string> rows;         // rows kiln.caps shows available
std::vector<std::string> rows_off;  // row_off reports
ClientNow client{};
bool have_client = true;
KilnUiScreen screen{};
bool have_screen = true;
std::map<std::string, uintptr_t> symbols;
std::map<std::string, int64_t> constants;
bool pointer_ok = true;                 // kiln.ui offers subscribe_pointer_press
KilnUiPointerFn pointer_fn = nullptr;   // what the service subscribed
void* pointer_user = nullptr;
bool cursor_ok = true;
float cursor[4] = {50, 50, 1920, 1080};  // x, y, client width, height
uint32_t target = 0;                     // kiln.ui's screen_target (a chest's entity)
struct Raw {
    uintptr_t target;
    std::string label;
    void* fn;
    void** original;
    int32_t priority;
};
struct Mid {
    uintptr_t target;
    std::string label;
    KilnMidFn fn;
};
std::vector<Raw> raws;
std::vector<Mid> mids;
KilnResult hook_result = KILN_OK;
std::vector<std::string> logs;
std::set<uintptr_t> unreadable;  // addresses whose reads fail (a guarded read of unmapped memory)
bool frames_ok = true;           // kiln.ui hands out its UI tick
void (*frame_fn)(uint64_t, void*) = nullptr;
void* frame_user = nullptr;
size_t writes = 0;
// kiln.types as every client has it (reset() sets these): keen::HudScreenType by name, and the struct fields kiln.ui's
// services read ("Type.field" -> offset, size)
std::map<std::string, int64_t> huds;
std::map<std::string, std::pair<uint64_t, uint32_t>> type_fields;

KilnOwner owner(const std::string& name) {
    static KilnOwner next = 1;
    const KilnOwner o = next++;
    owners[o] = name;
    alive.insert(o);
    ++version;
    return o;
}
void revoke(KilnOwner o) {
    alive.erase(o);
    ++version;
    owner_retired(o);  // production reg::add_owner_retiring calls this synchronously
}
size_t logged(const char* part) {
    size_t n = 0;
    for (const auto& l : logs) n += l.find(part) != std::string::npos;
    return n;
}

void no_original(void*) {}

void install() {
    Env& e = env();
    e.owner_name = [](KilnOwner o) { return alive.count(o) ? owners[o] : std::string("(revoked)"); };
    e.owner_alive = [](KilnOwner o) { return alive.count(o) != 0; };
    e.registry_version = [] { return version; };
    e.now_ms = [] { return clock_ms; };
    e.tick_ms = [] { return ticks; };
    e.client_side = [] { return client_side; };
    e.layout_supported = [] { return layout_supported; };
    e.row_available = [](const char* n) { return rows.count(n) != 0; };
    e.row_off = [](const char* n, const char*) { rows_off.push_back(n); };
    e.client = [](ClientNow* out) {
        *out = client;
        return have_client;
    };
    e.screen = [](KilnUiScreen* out) {
        *out = screen;
        return have_screen;
    };
    e.read = [](void* dst, uintptr_t src, size_t n) {
        if (!src) return false;
        for (uintptr_t a : unreadable)
            if (a >= src && a < src + n) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    };
    e.write = [](uintptr_t dst, const void* src, size_t n) {
        if (!dst) return false;
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        ++writes;
        return true;
    };
    e.symbol = [](const char* n, uintptr_t* out) {
        const auto it = symbols.find(n);
        if (it == symbols.end()) return false;
        *out = it->second;
        return true;
    };
    e.constant = [](const char* n, int64_t* out) {
        const auto it = constants.find(n);
        if (it == constants.end()) return false;
        *out = it->second;
        return true;
    };
    e.hook_raw = [](uintptr_t t, const char* label, int32_t priority, void* fn, void** original) {
        if (hook_result == KILN_OK) {
            raws.push_back({t, label, fn, original, priority});
            *original = reinterpret_cast<void*>(&no_original);  // kiln.hooks sets the continuation before it links
        }
        return hook_result;
    };
    e.hook_mid = [](uintptr_t t, const char* label, KilnMidFn fn) {
        if (hook_result == KILN_OK) mids.push_back({t, label, fn});
        return hook_result;
    };
    e.subscribe_pointer = [](KilnUiPointerFn fn, void* user) {
        if (!pointer_ok) return false;
        pointer_fn = fn;
        pointer_user = user;
        return true;
    };
    e.call_click = [](KilnUiSlotClickFn fn, const KilnUiSlotClick* c, void* user) {
        try {
            fn(c, user);
            return true;
        } catch (...) {
            return false;
        }
    };
    e.screen_target = [] { return target; };
    e.cursor_client = [](float* x, float* y, float* w, float* h) {
        if (!cursor_ok) return false;
        *x = cursor[0];
        *y = cursor[1];
        *w = cursor[2];
        *h = cursor[3];
        return true;
    };
    // the host stand-in of the SEH guard: a provider "faults" by throwing
    e.call_value = [](KilnUiValueFn fn, const KilnUiProviderContext* c, const KilnUiItemView* v,
                      const KilnUiBarValue* in, KilnUiBarEdit* ed, void* user, KilnResult* rc) {
        try {
            *rc = fn(c, v, in, ed, user);
            return true;
        } catch (...) {
            return false;
        }
    };
    e.call_changed = [](KilnUiValueChangedFn fn, const KilnUiValueChange* c, void* user) {
        try {
            fn(c, user);
            return true;
        } catch (...) {
            return false;
        }
    };
    e.call_lines = [](KilnUiLinesFn fn, const KilnUiProviderContext* c, const KilnUiItemView* v, KilnUiLineWriter* w,
                      void* user, KilnResult* rc) {
        try {
            *rc = fn(c, v, w, user);
            return true;
        } catch (...) {
            return false;
        }
    };
    e.call_slots = [](KilnUiSlotsFn fn, const KilnUiSlotsFrame* f, const KilnUiVisibleSlot* sl, uint32_t n,
                      void* user) {
        try {
            fn(f, sl, n, user);
            return true;
        } catch (...) {
            return false;
        }
    };
    e.call_slots_v2 = [](KilnUiSlotsFnV2 fn, const KilnUiSlotsFrame* f, const KilnUiVisibleSlotV2* sl, uint32_t n, void* user) {
        try { fn(f, sl, n, user); return true; } catch (...) { return false; }
    };
    e.subscribe_frames = [](void (*fn)(uint64_t, void*), void* user) {
        if (!frames_ok) return false;
        frame_fn = fn;
        frame_user = user;
        return true;
    };
    e.log = [](int, const char* text) { logs.emplace_back(text); };
    e.call_damage_handler = [](KilnUiDamageNumberFn fn, const KilnUiDamageNumberEvent* ev,
                               KilnUiDamageNumberEdit* ed, void* user) {
        try {
            fn(ev, ed, user);
            return true;
        } catch (...) {
            return false;
        }
    };
    e.hud_value = [](const char* name) -> int64_t {
        const auto it = huds.find(name);
        return it == huds.end() ? -1 : it->second;
    };
    e.type_field = [](const char* type, const char* field, uint64_t* offset, uint32_t* size) {
        const auto it = type_fields.find(std::string(type) + "." + field);
        if (it == type_fields.end()) return false;
        *offset = it->second.first;
        *size = it->second.second;
        return true;
    };
}
void end_frame(uint64_t frame) {
    if (frame_fn) frame_fn(frame, frame_user);
}

bool always_installed(uint32_t) { return true; }

// A clean service: no registrations, no text, every row available, every list "installed" by a no-op installer.
void reset() {
    kiln::uivalues::reset_for_tests();
    kiln::uivalues::item_detail_reset_for_tests();
    owners.clear();
    alive.clear();
    version = 1;
    clock_ms = 1000;
    client_side = true;
    layout_supported = true;
    rows = {"ui.values.detail", "ui.values.slot",          "ui.values.held",
            "ui.values.hud",    "ui.values.tooltip_lines", "ui.slots.inspect", "kiln.ui"};
    rows_off.clear();
    client = ClientNow{};
    have_client = true;
    screen = KilnUiScreen{};
    screen.size = sizeof screen;
    have_screen = true;
    target = 0;
    symbols.clear();
    constants.clear();
    raws.clear();
    mids.clear();
    hook_result = KILN_OK;
    logs.clear();
    unreadable.clear();
    writes = 0;
    frames_ok = true;
    frame_fn = nullptr;
    frame_user = nullptr;
    for (uint32_t l = 0; l < kLists; ++l) set_installer(l, &always_installed);
    pointer_ok = true;
    pointer_fn = nullptr;
    pointer_user = nullptr;
    cursor_ok = true;
    huds = {{"Invalid", 0},     {"InGame", 1},           {"FlameAltar", 12},      {"StorageChest", 22},
            {"StationBasedCrafting", 25}, {"NpcDialog", 26}, {"NpcCrafting", 27}, {"FactoryCrafting", 28}, {"NoUi", 51},
            {"AltarUpgrade", 13}, {"FlameUpgrade", 14}, {"AltarDeactivate", 15}, {"AltarReskill", 16},
            {"AltarItemPickup", 17}};
    type_fields = {{"keen::ecs::ClientInteractionOffer.isOffered", {0x8, 1}},
                   {"keen::ecs::InteractionLock.requiredItem", {0x10, 4}},
                   {"keen::ecs::InteractionLock.requiredPermission", {0x14, 1}},
                   {"keen::ecs::ClientInteractionLock.itemUsed", {0, 1}}};
    kiln::uivalues::clicks_reset_for_tests();
}
}  // namespace fake

namespace {

const KilnUiValuesApi* T() { return table(); }

KilnUiRegistration reg_record() {
    KilnUiRegistration r{};
    r.size = sizeof r;
    return r;
}

// ---- providers used by the tests ----
struct Calls {
    std::vector<std::string> order;
};
Calls g_calls;

KilnResult KILN_CALL pass(const KilnUiProviderContext*, const KilnUiItemView*, const KilnUiBarValue*, KilnUiBarEdit*,
                          void* user) {
    g_calls.order.push_back(user ? static_cast<const char*>(user) : "pass");
    return KILN_OK;
}

struct Script {  // what a scripted provider does on each call
    const char* name = "";
    int throws = 0;  // the next n calls throw
    KilnResult result = KILN_OK;
    uint32_t reason = 0;
    uint32_t flags = 0;
    float fraction = 0;
    uint32_t current = 0, maximum = 0;
    KilnUiTextId label = 0;
    const char* intern = nullptr;  // interned before returning; its id becomes the label when label_from_intern
    bool label_from_intern = false;
    KilnUiTextId interned = 0;
    KilnResult intern_rc = KILN_OK;
    KilnUiBarValue seen{};  // the input of the last call
    KilnUiItemView view{};
    KilnHandle unsubscribe = 0;   // removed during the call
    bool subscribe_more = false;  // registers another provider during the call
    int calls = 0;
};

KilnResult KILN_CALL scripted(const KilnUiProviderContext* c, const KilnUiItemView* v, const KilnUiBarValue* in,
                              KilnUiBarEdit* e, void* user) {
    auto* s = static_cast<Script*>(user);
    ++s->calls;
    g_calls.order.push_back(s->name);
    s->seen = *in;
    s->view = *v;
    if (s->unsubscribe) T()->unsubscribe(s->unsubscribe);
    if (s->subscribe_more) {
        auto r = reg_record();
        T()->subscribe(c->owner, c->kind, 0, &pass, const_cast<char*>("added-in-callback"), &r);
    }
    if (s->throws > 0) {
        --s->throws;
        throw std::runtime_error("provider bug");
    }
    if (s->intern) {
        s->intern_rc = c->text->intern(c, KilnStr{s->intern, std::strlen(s->intern)}, &s->interned);
        if (s->label_from_intern) e->label_id = s->interned;
    }
    if (!s->label_from_intern) e->label_id = s->label;
    e->flags = s->flags;
    e->fraction = s->fraction;
    e->current = s->current;
    e->maximum = s->maximum;
    e->reason = s->reason;
    return s->result;
}

KilnUiBarValue game_value(uint32_t kind, float fraction, uint32_t current, uint32_t maximum) {
    KilnUiBarValue v{};
    v.size = sizeof v;
    v.kind = kind;
    v.fraction = fraction;
    v.current = current;
    v.maximum = maximum;
    return v;
}

KilnUiItemView item_view(uint32_t item) {
    KilnUiItemView v{};
    v.size = sizeof v;
    v.item = item;
    return v;
}

KilnHandle add_value(KilnOwner o, uint32_t kind, uint32_t item, KilnUiValueFn fn, void* user) {
    auto r = reg_record();
    const KilnResult rc = T()->subscribe(o, kind, item, fn, user, &r);
    return rc == KILN_OK && r.ok ? r.handle : 0;
}

// ======================================================================================================== S1: registry
void table_and_arguments() {
    fake::reset();
    CHECK(T()->header.size == sizeof(KilnUiValuesApi) && T()->header.version == KILN_UI_VALUES_VERSION,
          "table: header {%u, %u}", T()->header.size, T()->header.version);
    const KilnOwner o = fake::owner("mod:args");
    auto r = reg_record();
    CHECK(T()->subscribe(o, KUI_DETAIL, 0, &pass, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "arguments: no result record -> INVALID_ARGUMENT");
    KilnUiRegistration small{};
    small.size = sizeof small - 1;
    CHECK(T()->subscribe(o, KUI_DETAIL, 0, &pass, nullptr, &small) == KILN_ERR_INVALID_ARGUMENT,
          "arguments: a result record smaller than v1 -> INVALID_ARGUMENT");
    CHECK(T()->subscribe(0, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT,
          "arguments: owner 0 -> INVALID_ARGUMENT");
    CHECK(T()->subscribe(o, KUI_DETAIL, 0, nullptr, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT,
          "arguments: no callback -> INVALID_ARGUMENT");
    CHECK(T()->subscribe(o, 6, 0, &pass, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT,
          "arguments: kind 6 -> INVALID_ARGUMENT");
    CHECK(T()->subscribe(o, KUI_HEALTH, 7, &pass, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT &&
              T()->subscribe(o, KUI_MANA, 7, &pass, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT,
          "arguments: a HUD kind with an item filter -> INVALID_ARGUMENT");
    CHECK(r.ok == 0 && r.handle == 0, "arguments: a refused call leaves ok 0 and handle 0");
    fake::client_side = false;
    CHECK(T()->subscribe(o, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE,
          "side: a dedicated server -> UNAVAILABLE");
    fake::client_side = true;
    fake::rows.erase("ui.values.held");
    CHECK(T()->subscribe(o, KUI_HELD, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE,
          "capability: ui.values.held not available (the client gate holds it) -> UNAVAILABLE");
    CHECK(T()->subscribe(o, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_OK && r.ok == 1 && r.handle != 0,
          "capability: ui.values.detail available -> registered (each kind alone)");
    // a kind whose hooks cannot be installed stays off and says so in kiln.caps
    set_installer(KUI_SLOT, [](uint32_t) { return false; });
    CHECK(T()->subscribe(o, KUI_SLOT, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE && fake::rows_off.size() == 1 &&
              fake::rows_off[0] == "ui.values.slot",
          "install: a failed install -> UNAVAILABLE and the row reported off (%zu reports)", fake::rows_off.size());
    CHECK(T()->subscribe(o, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_OK && r.ok == 1,
          "install: the other kinds still register");
    const KilnOwner gone = fake::owner("mod:gone");
    fake::revoke(gone);
    CHECK(T()->subscribe(gone, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_ERR_REVOKED, "owner: retired -> REVOKED");
    CHECK(T()->unsubscribe(12345) == KILN_ERR_NOT_FOUND && T()->unsubscribe(0) == KILN_ERR_NOT_FOUND,
          "unsubscribe: a handle that is not this service's -> NOT_FOUND");
    KilnUiSlotsFrame fr{};
    fr.size = sizeof fr;
    uint32_t req = 0;
    CHECK(T()->copy_slots(o, 0, 0, &fr, nullptr, 0, &req) == KILN_OK && fr.ok == 0 && fr.reason == KUI_NO_FRAME &&
              T()->copy_slots(o, 0, 0, nullptr, nullptr, 0, &req) == KILN_ERR_INVALID_ARGUMENT &&
              T()->copy_slots(0, 0, 0, &fr, nullptr, 0, &req) == KILN_ERR_INVALID_ARGUMENT,
          "copy_slots: arguments checked; no frame yet -> KUI_NO_FRAME");
}

void quota() {
    fake::reset();
    const KilnOwner a = fake::owner("mod:greedy");
    std::vector<KilnHandle> hs;
    for (int i = 0; i < 128; ++i) {
        auto r = reg_record();
        const KilnResult rc = (i % 2) ? T()->subscribe(a, KUI_SLOT, 0, &pass, nullptr, &r)
                                      : T()->tooltip_lines(
                                            a, 0,
                                            [](const KilnUiProviderContext*, const KilnUiItemView*, KilnUiLineWriter*,
                                               void*) -> KilnResult { return KILN_OK; },
                                            nullptr, &r);
        if (rc == KILN_OK && r.ok) hs.push_back(r.handle);
    }
    CHECK(hs.size() == 128 && active("mod:greedy") == 128, "quota: 128 registrations (value and line lists together)");
    auto r = reg_record();
    r.ok = 7;
    r.handle = 99;
    CHECK(T()->subscribe(a, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_OK && r.ok == 0 &&
              r.reason == KUI_REGISTRATION_BUDGET && r.handle == 0,
          "quota: the 129th -> KILN_OK, ok 0, KUI_REGISTRATION_BUDGET, handle 0 (ok %u reason %u)", r.ok, r.reason);
    const KilnOwner reload = fake::owner("mod:greedy");  // the same mod loaded again: the same stable id
    r = reg_record();
    CHECK(T()->subscribe(reload, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_OK && r.ok == 0 &&
              r.reason == KUI_REGISTRATION_BUDGET,
          "quota: counted per stable mod id, not per owner");
    const KilnOwner b = fake::owner("mod:other");
    r = reg_record();
    CHECK(T()->subscribe(b, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_OK && r.ok == 1,
          "quota: another mod is not affected");
    CHECK(T()->unsubscribe(hs[5]) == KILN_OK && T()->unsubscribe(hs[5]) == KILN_ERR_NOT_FOUND,
          "unsubscribe: once OK, then NOT_FOUND");
    r = reg_record();
    CHECK(T()->subscribe(a, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_OK && r.ok == 1 && active("mod:greedy") == 128,
          "quota: a removal frees one place");
    fake::revoke(a);
    r = reg_record();
    CHECK(
        T()->subscribe(reload, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_OK && r.ok == 1 && active("mod:greedy") == 1,
        "quota: the retired owner's registrations are dropped and free the mod's places (%zu held)",
        active("mod:greedy"));
}

void order_and_queued_changes() {
    fake::reset();
    const KilnOwner o = fake::owner("mod:order");
    Script s1, s2, s3;
    s1.name = "first";
    s2.name = "second";
    s3.name = "third";
    const KilnHandle h1 = add_value(o, KUI_DETAIL, 0, &scripted, &s1);
    const KilnHandle h2 = add_value(o, KUI_DETAIL, 0, &scripted, &s2);
    add_value(o, KUI_DETAIL, 0, &scripted, &s3);
    g_calls.order.clear();
    run_chain(KUI_DETAIL, item_view(42), game_value(KUI_DETAIL, 0.5f, 5, 10), {});
    CHECK(g_calls.order == (std::vector<std::string>{"first", "second", "third"}),
          "order: providers run in registration order");
    // During a dispatch: the first removes the second and registers a new one.
    s1.unsubscribe = h2;
    s1.subscribe_more = true;
    g_calls.order.clear();
    run_chain(KUI_DETAIL, item_view(42), game_value(KUI_DETAIL, 0.5f, 5, 10), {});
    CHECK(g_calls.order == (std::vector<std::string>{"first", "third"}),
          "queued: a provider removed during a dispatch is not called again; one added runs from the next dispatch "
          "(%zu calls)",
          g_calls.order.size());
    s1.unsubscribe = 0;
    s1.subscribe_more = false;
    g_calls.order.clear();
    run_chain(KUI_DETAIL, item_view(42), game_value(KUI_DETAIL, 0.5f, 5, 10), {});
    CHECK(g_calls.order == (std::vector<std::string>{"first", "third", "added-in-callback"}),
          "queued: the next dispatch sees the change, in registration order");
    // Item filter: 0 = any nonempty item.
    T()->unsubscribe(h1);
    Script only;
    only.name = "item-7";
    add_value(o, KUI_SLOT, 7, &scripted, &only);
    Script anyitem;
    anyitem.name = "any";
    add_value(o, KUI_SLOT, 0, &scripted, &anyitem);
    run_chain(KUI_SLOT, item_view(8), game_value(KUI_SLOT, 1, 0, 0), {});
    run_chain(KUI_SLOT, item_view(0), game_value(KUI_SLOT, 1, 0, 0), {});
    run_chain(KUI_SLOT, item_view(7), game_value(KUI_SLOT, 1, 0, 0), {});
    CHECK(only.calls == 1 && anyitem.calls == 2,
          "filter: an item filter matches its item only; 0 matches every nonempty item, never item 0 (%d, %d)",
          only.calls, anyitem.calls);
    // A retired owner's provider is not called once the registry moved.
    fake::revoke(o);
    g_calls.order.clear();
    run_chain(KUI_DETAIL, item_view(42), game_value(KUI_DETAIL, 0.5f, 5, 10), {});
    CHECK(g_calls.order.empty() && !any(KUI_DETAIL),
          "revoke: a retired owner's providers are gone at the next dispatch");
}

uint32_t faults_of(uint32_t list) {
    const auto l = providers(list);
    return l->empty() ? 0 : l->front()->faults.load();
}

void faults() {
    fake::reset();
    const KilnOwner o = fake::owner("mod:faulty");
    Script s;
    s.name = "faulty";
    s.throws = 4;
    s.flags = KUI_FRACTION;
    s.fraction = 0.25f;
    add_value(o, KUI_SLOT, 0, &scripted, &s);
    KilnUiBarValue v{};
    for (int i = 0; i < 4; ++i) v = run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1.0f, 3, 4), {});
    CHECK(any(KUI_SLOT) && faults_of(KUI_SLOT) == 4 && v.fraction == 1.0f,
          "faults: four throws in a row: still registered, a faulting provider's edit is dropped (%u faults)",
          faults_of(KUI_SLOT));
    v = run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1.0f, 3, 4), {});
    CHECK(any(KUI_SLOT) && faults_of(KUI_SLOT) == 0 && v.fraction == 0.25f,
          "faults: an accepted edit resets the count");
    CHECK(fake::logged("fault 1 of 5") == 1, "faults: the first fault of a run is logged once");
    s.result = KILN_ERR_UNAVAILABLE;  // refusals: no fault, no reset
    s.reason = 77;
    s.throws = 1;
    run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1.0f, 3, 4), {});
    for (int i = 0; i < 6; ++i) v = run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1.0f, 3, 4), {});
    CHECK(any(KUI_SLOT) && faults_of(KUI_SLOT) == 1 && v.fraction == 1.0f,
          "faults: six refusals neither count nor reset (%u), the refused edit is not applied", faults_of(KUI_SLOT));
    CHECK(fake::logged("refused its edit (reason 1)") == 1,
          "faults: an unknown refusal reason becomes KUI_REJECTED, logged once per reason");
    s.result = KILN_ERR_INTERNAL;  // what a managed bridge returns for an exception it caught
    run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1.0f, 3, 4), {});
    s.result = KILN_OK;
    s.flags = 0x80;  // an unknown flag: an invalid edit
    run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1.0f, 3, 4), {});
    s.flags = KUI_LABEL;  // a label on a slot
    run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1.0f, 3, 4), {});
    CHECK(any(KUI_SLOT) && faults_of(KUI_SLOT) == 4, "faults: KILN_ERR_INTERNAL and invalid edits count (%u)",
          faults_of(KUI_SLOT));
    s.throws = 1;
    run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1.0f, 3, 4), {});
    const int calls = s.calls;
    run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1.0f, 3, 4), {});
    CHECK(!any(KUI_SLOT) && s.calls == calls && fake::logged("removed after 5 faults") == 1,
          "faults: the fifth in a row removes it (not called again), logged once");
    CHECK(active("mod:faulty") == 0, "faults: the removal frees its quota place");
}

// ===================================================================================================== S1: text store
KilnResult intern_as(const char* mod, std::string_view s, KilnUiTextId* id) { return text::intern(mod, s, id); }

void text_store() {
    fake::reset();
    KilnUiTextId a = 0, b = 0, c = 0;
    CHECK(intern_as("mod:t", "", &a) == KILN_OK && a == 0 && text::usage("mod:t").charged == 0,
          "text: \"\" is id 0, free");
    CHECK(intern_as("mod:t", "Fuel", &a) == KILN_OK && a != 0 && intern_as("mod:t", "Fuel", &b) == KILN_OK && a == b,
          "text: the same bytes again -> the same id");
    CHECK(text::usage("mod:t").charged == 4 + 1 + 64 + 16 && text::usage("mod:t").strings == 1,
          "text: charged once: bytes + 1 + 64 + 16 (%llu)", (unsigned long long)text::usage("mod:t").charged);
    CHECK(intern_as("mod:u", "Fuel", &c) == KILN_OK && c == a && text::usage("mod:u").charged == 85 &&
              text::usage_all().strings == 1 && text::usage_all().charged == 4 + 65 + 16 + 16,
          "text: another mod's identical bytes share the string; that mod pays its full charge, the store one entry "
          "+ two memberships (%llu)",
          (unsigned long long)text::usage_all().charged);
    CHECK(intern_as("mod:t", "fuel", &b) == KILN_OK && b != a, "text: exact bytes, no case folding");
    std::string_view v;
    CHECK(text::bytes(a, &v) && v == "Fuel" && text::held_by(a, "mod:t") && text::held_by(a, "mod:u") &&
              !text::held_by(a, "mod:x"),
          "text: resolve and membership");
    CHECK(!text::bytes(12345, &v) && !text::bytes(a + 1000, &v), "text: an id the store did not hand out is unknown");
    // UTF-8
    const char* bad[] = {"\xff", "\xc0\x80", "\xe0\x80\xaf", "\xed\xa0\x80", "\xf4\x90\x80\x80", "abc\xe2\x82", "\x80"};
    int refused = 0;
    for (const char* s : bad) refused += intern_as("mod:t", s, &b) == KILN_ERR_INVALID_ARGUMENT && b == 0;
    CHECK(refused == 7,
          "text: invalid UTF-8 (bad byte, overlong, surrogate, above U+10FFFF, cut, lone continuation) "
          "-> INVALID_ARGUMENT (%d of 7)",
          refused);
    CHECK(intern_as("mod:t", std::string_view("a\0b", 3), &b) == KILN_ERR_INVALID_ARGUMENT,
          "text: an embedded NUL -> INVALID_ARGUMENT");
    CHECK(intern_as("mod:t", "Wasserkanne \xc3\x9c\xc3\xb6\xc3\x9f \xe2\x82\xac \xf0\x9f\x94\xa5", &b) == KILN_OK,
          "text: valid multi-byte UTF-8 is taken");
    CHECK(intern_as("mod:t", std::string(4096, 'x'), &b) == KILN_OK &&
              intern_as("mod:t", std::string(4097, 'x'), &c) == KILN_ERR_BUFFER_TOO_SMALL && c == 0,
          "text: 4096 bytes taken, 4097 refused (TEXT_BUDGET)");
    CHECK(fake::logged("text from mod:t refused (a string over 4096 bytes)") == 1, "text: the refusal is logged");
    intern_as("mod:t", std::string(4097, 'y'), &c);
    CHECK(fake::logged("text from mod:t refused") == 1, "text: the same refusal again is not logged again");
    // the canonical empty text and game tuples
    text::GameText gt{};
    CHECK(text::game_text(0, &gt) && gt.n == 0 && gt.p && gt.fnv == 0xcbf29ce484222325ull && text::game_text(a, &gt) &&
              gt.n == 4 && std::memcmp(gt.p, "Fuel", 4) == 0 && gt.p[4] == 0 && gt.fnv == text::fnv64("Fuel", 4),
          "text: GameText tuples point at permanent NUL-terminated bytes with the signed-byte FNV");
    CHECK(text::fnv64("\xc3\x9c", 2) != 0xcbf29ce484222325ull &&
              text::fnv64("\xc3\x9c", 2) ==
                  ((((0xcbf29ce484222325ull ^ 0xffffffffffffffc3ull) * 0x100000001b3ull) ^ 0xffffffffffffff9cull) *
                   0x100000001b3ull),
          "text: non-ASCII bytes hash sign-extended (kiln.ui's convention)");
}

void text_rate_and_budgets() {
    fake::reset();
    KilnUiTextId id = 0;
    int ok = 0;
    for (int i = 0; i < 200; ++i) ok += intern_as("mod:fast", "s" + std::to_string(i), &id) == KILN_OK;
    CHECK(ok == 128, "rate: a burst of 128 new strings, then refused (%d)", ok);
    CHECK(intern_as("mod:fast", "s5", &id) == KILN_OK, "rate: a string the mod already holds is not a new one");
    CHECK(intern_as("mod:slow", "s500", &id) == KILN_OK, "rate: per mod");
    fake::clock_ms += 1000;
    ok = 0;
    for (int i = 200; i < 400; ++i) ok += intern_as("mod:fast", "s" + std::to_string(i), &id) == KILN_OK;
    CHECK(ok == 64, "rate: 64 more after one second (%d)", ok);
    CHECK(fake::logged("more than 64 new strings a second") == 2,
          "rate: logged once per refusal run (twice for two runs)");

    // 8 MiB per mod: 4096-byte strings cost 4177; 2008 fit (8,387,416), the 2009th does not
    fake::reset();
    int n = 0;
    KilnResult rc = KILN_OK;
    for (int i = 0; i < 2100 && rc == KILN_OK; ++i) {
        fake::clock_ms += 1000;
        std::string s(4096, 'a');
        std::snprintf(s.data(), 16, "%08d", i);
        s[8] = 'a';
        rc = intern_as("mod:big", s, &id);
        n += rc == KILN_OK;
    }
    CHECK(n == 2008 && rc == KILN_ERR_BUFFER_TOO_SMALL && text::usage("mod:big").charged <= kModTextBudget,
          "budget: 8 MiB per mod: %d strings of 4096 bytes, then TEXT_BUDGET (%llu charged)", n,
          (unsigned long long)text::usage("mod:big").charged);
    CHECK(intern_as("mod:small", "still fine", &id) == KILN_OK, "budget: other mods still intern");
    CHECK(fake::logged("8 MiB text budget") == 1, "budget: logged");

    // 64 MiB in all: eight full mods (16,064 strings) fit; two more strings of a ninth do, the third does not
    fake::reset();
    rc = KILN_OK;
    int total = 0;
    for (int m = 0; m < 9 && rc == KILN_OK; ++m) {
        const std::string mod = "mod:m" + std::to_string(m);
        for (int i = 0; i < 2008; ++i) {
            fake::clock_ms += 1000;
            std::string s(4096, 'b');
            std::snprintf(s.data(), 24, "%02d-%08d", m, i);
            s[11] = 'b';
            rc = intern_as(mod.c_str(), s, &id);
            if (rc != KILN_OK) break;
            ++total;
        }
    }
    CHECK(total == 16066 && rc == KILN_ERR_BUFFER_TOO_SMALL && text::usage_all().charged <= kGlobalTextBudget &&
              fake::logged("64 MiB text store is full") == 1,
          "budget: the 64 MiB store refuses at %d strings (%llu charged)", total,
          (unsigned long long)text::usage_all().charged);

    // 65,536 strings in all
    fake::reset();
    rc = KILN_OK;
    total = 0;
    for (int m = 0; m < 600 && rc == KILN_OK; ++m) {
        const std::string mod = "mod:n" + std::to_string(m);
        for (int i = 0; i < 120; ++i) {
            rc = intern_as(mod.c_str(), std::to_string(m * 1000 + i), &id);
            if (rc != KILN_OK) break;
            ++total;
        }
    }
    CHECK(total == 65536 && rc == KILN_ERR_BUFFER_TOO_SMALL && fake::logged("65,536 strings") == 1,
          "budget: 65,536 strings in all, then TEXT_BUDGET (%d)", total);
    CHECK(intern_as("mod:n0", "0", &id) == KILN_OK, "budget: a held string is still found when the store is full");
}

// Text through a provider's context: only during its callback, charged to its mod, kept after the owner is gone.
struct TextScript {
    std::string want;
    KilnUiTextId id = 0;
    KilnResult rc = KILN_ERR_INTERNAL;
    KilnResult resolve_rc = KILN_ERR_INTERNAL;
    KilnStr resolved{};
    KilnUiTextId foreign = 0;
    KilnResult foreign_rc = KILN_OK;
    KilnResult input_rc = KILN_ERR_INTERNAL;
    KilnUiProviderContext ctx{};  // a copy: the service's context is gone when the callback returned
    bool set_label = true;
};
KilnResult KILN_CALL text_provider(const KilnUiProviderContext* c, const KilnUiItemView*, const KilnUiBarValue* in,
                                   KilnUiBarEdit* e, void* user) {
    auto* s = static_cast<TextScript*>(user);
    s->ctx = *c;
    s->rc = c->text->intern(c, KilnStr{s->want.data(), s->want.size()}, &s->id);
    s->resolve_rc = c->text->resolve(c, s->id, &s->resolved);
    if (s->foreign) s->foreign_rc = c->text->resolve(c, s->foreign, &s->resolved);
    if (in->label_is_override && in->label_id) {
        KilnStr x{};
        s->input_rc = c->text->resolve(c, in->label_id, &x);
    }
    if (s->set_label) {
        e->flags = KUI_LABEL;
        e->label_id = s->id;
    }
    return KILN_OK;
}

void text_through_providers() {
    fake::reset();
    const KilnOwner o = fake::owner("mod:labels");
    TextScript s;
    s.want = "Charges";
    add_value(o, KUI_DETAIL, 0, &text_provider, &s);
    const KilnUiBarValue v = run_chain(KUI_DETAIL, item_view(3), game_value(KUI_DETAIL, 1, 1, 1), {});
    CHECK(s.rc == KILN_OK && s.id != 0 && v.label_is_override == 1 && v.label_id == s.id,
          "context: intern in the callback, LABEL with the id replaces the label");
    CHECK(s.resolve_rc == KILN_OK && std::string_view(s.resolved.ptr, s.resolved.len) == "Charges",
          "context: resolve of its own id");
    KilnUiTextId late = 0;
    KilnStr x{};
    CHECK(s.ctx.text->intern(&s.ctx, KilnStr{"late", 4}, &late) == KILN_ERR_INVALID_ARGUMENT &&
              s.ctx.text->resolve(&s.ctx, s.id, &x) == KILN_ERR_INVALID_ARGUMENT,
          "context: intern and resolve after the callback returned -> INVALID_ARGUMENT");
    CHECK(text::usage("mod:labels").strings == 1, "context: charged to the provider's stable mod id");

    // a second mod: the first one's id is foreign to it, except as its input label
    const KilnOwner o2 = fake::owner("mod:second");
    TextScript s2;
    s2.want = "Other";
    s2.foreign = s.id;
    s2.set_label = false;
    add_value(o2, KUI_DETAIL, 0, &text_provider, &s2);
    run_chain(KUI_DETAIL, item_view(3), game_value(KUI_DETAIL, 1, 1, 1), {});
    CHECK(s2.input_rc == KILN_OK, "context: the input's label (an earlier provider's) resolves");
    s2.foreign = 0;
    // a foreign id that is not the input label: reach it by giving it as the first provider's own later
    TextScript s3;
    s3.want = "Third";
    s3.set_label = false;
    const KilnOwner o3 = fake::owner("mod:third");
    KilnUiTextId third_id = 0;
    text::intern("mod:fourth", "not yours", &third_id);
    s3.foreign = third_id;
    add_value(o3, KUI_SLOT, 0, &text_provider, &s3);
    run_chain(KUI_SLOT, item_view(3), game_value(KUI_SLOT, 1, 1, 1), {});
    CHECK(s3.foreign_rc == KILN_ERR_NOT_FOUND, "context: another mod's id -> NOT_FOUND");

    // owner revoke keeps the bytes (and the id, and the charge)
    text::GameText before{};
    text::game_text(s.id, &before);
    fake::revoke(o);
    run_chain(KUI_DETAIL, item_view(3), game_value(KUI_DETAIL, 1, 1, 1), {});
    text::GameText after{};
    CHECK(!any(KUI_DETAIL) || active("mod:labels") == 0, "revoke: the owner's registrations are gone");
    CHECK(text::game_text(s.id, &after) && after.p == before.p && std::string_view(after.p, after.n) == "Charges" &&
              text::usage("mod:labels").strings == 1,
          "revoke: the bytes stay at the same address with their id and charge");
    const KilnOwner again = fake::owner("mod:labels");  // the mod reloads
    TextScript s4;
    s4.want = "Charges";
    add_value(again, KUI_DETAIL, 0, &text_provider, &s4);
    run_chain(KUI_DETAIL, item_view(3), game_value(KUI_DETAIL, 1, 1, 1), {});
    CHECK(s4.id == s.id && text::usage("mod:labels").strings == 1 && text::usage("mod:labels").charged == 7 + 65 + 16,
          "reload: the same mod id gets the same id back with no new charge");
}

// A refused intern (budget) refuses the callback's edit whatever it returns; a refusal is not a fault.
void text_latch() {
    fake::reset();
    const KilnOwner o = fake::owner("mod:latch");
    Script s;
    s.name = "latch";
    s.intern = nullptr;
    s.flags = KUI_FRACTION;
    s.fraction = 0.5f;
    std::string big(4097, 'z');
    s.intern = big.c_str();
    add_value(o, KUI_SLOT, 0, &scripted, &s);
    KilnUiBarValue v{};
    for (int i = 0; i < 6; ++i) v = run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1, 0, 0), {});
    CHECK(s.intern_rc == KILN_ERR_BUFFER_TOO_SMALL && v.fraction == 1.0f && any(KUI_SLOT),
          "latch: an intern over a limit refuses the edit (fraction stays %.2f) and is not a fault", v.fraction);
    // 64 KiB per callback: sixteen strings of 4096 bytes fit, the seventeenth does not
    struct Many {
        int ok = 0;
        KilnResult last = KILN_OK;
    } many;
    fake::reset();
    const KilnOwner o2 = fake::owner("mod:many");
    auto fn = [](const KilnUiProviderContext* c, const KilnUiItemView*, const KilnUiBarValue*, KilnUiBarEdit* e,
                 void* user) -> KilnResult {
        auto* m = static_cast<Many*>(user);
        for (int i = 0; i < 17; ++i) {
            std::string s(4096, 'q');
            s[0] = static_cast<char>('a' + i);
            KilnUiTextId id = 0;
            m->last = c->text->intern(c, KilnStr{s.data(), s.size()}, &id);
            m->ok += m->last == KILN_OK;
        }
        e->flags = KUI_FRACTION;
        e->fraction = 0.25f;
        return KILN_OK;
    };
    add_value(o2, KUI_SLOT, 0, fn, &many);
    v = run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1, 0, 0), {});
    CHECK(many.ok == 16 && many.last == KILN_ERR_BUFFER_TOO_SMALL && v.fraction == 1.0f,
          "latch: 64 KiB per callback (%d strings of 4096 taken), and the callback is refused", many.ok);
}

// ========================================================================================= S2: detail and slot bars
// Fake game memory: a temporary Bar descriptor, a thumbnail descriptor whose +0x18 points at ItemDetail's record, a
// slot's ItemView and the UI frame's chain to the water charge amount. Offsets are the client's (sigdb).
struct alignas(16) Mem {
    uint8_t bar[0x50];
    uint8_t thumb[0x40];
    uint8_t record[0x180];
    uint8_t slot_view[0x48];
    uint8_t app[0x100], data[0x10], state[0x40], play[0x80], registry[0x40], resource[0x100];
    uintptr_t ui_app;
};
Mem g_mem;

template <class T>
void put(uint8_t* base, size_t at, T v) {
    std::memcpy(base + at, &v, sizeof v);
}
template <class T>
T get(const uint8_t* base, size_t at) {
    T v;
    std::memcpy(&v, base + at, sizeof v);
    return v;
}
uintptr_t addr(const void* p) { return reinterpret_cast<uintptr_t>(p); }

const text::GameText kGameLabel{"Water", 5, 0x1234};

void fill_bar(float fraction, uint32_t current, uint32_t maximum) {
    std::memset(g_mem.bar, 0xCD, sizeof g_mem.bar);
    put(g_mem.bar, 0, fraction);
    put(g_mem.bar, 4, current);
    put(g_mem.bar, 8, maximum);
    put(g_mem.bar, 0x38, kGameLabel);
}
// An ItemView prefix: page, index, item, count, pide, fuel / max (u16).
void fill_view_bytes(uint8_t* v, uint32_t page, uint8_t index, uint32_t item, uint32_t count, uint32_t pide,
                     uint16_t fuel, uint16_t fuel_max) {
    std::memset(v, 0, 0x48);
    put(v, 0, page);
    put(v, 4, index);
    put(v, 8, item);
    put(v, 0x10, count);
    put(v, 0x14, pide);
    put(v, 0x18, uint32_t{70});
    put(v, 0x1c, uint32_t{100});
    put(v, 0x20, fuel);
    put(v, 0x22, fuel_max);
    put(v, 0x24, uint32_t{3});
    put(v, 0x2c, uint8_t{2});
}

void prime_bars() {
    fake::reset();
    kiln::uivalues::g_bars = {};
    kiln::uivalues::g_charges_tried = false;
    set_installer(KUI_DETAIL, &kiln::uivalues::install_bars);
    set_installer(KUI_SLOT, &kiln::uivalues::install_bars);
    fake::symbols = {{"ui/DetailBarDraw", 0x140c1401aull}, {"ui/SlotBarDraw", 0x140c05895ull}};
    fake::constants = {{"ui/bar.fraction", 0},
                       {"ui/bar.current", 4},
                       {"ui/bar.max", 8},
                       {"ui/bar.label", 0x38},
                       {"ui/detail.view", 0x18},
                       {"ui/view.stride", 0x48},
                       {"ui/view.inventoryPage", 0},
                       {"ui/view.slotIndex", 4},
                       {"ui/view.item", 8},
                       {"ui/view.count", 0x10},
                       {"ui/view.pide", 0x14},
                       {"ui/view.durability", 0x18},
                       {"ui/view.durabilityMax", 0x1c},
                       {"ui/view.fuel", 0x20},
                       {"ui/view.fuelMax", 0x22},
                       {"ui/view.level", 0x24},
                       {"ui/view.rarity", 0x2c},
                       {"ui/ui.data", 0xd0},
                       {"ui/state.play", 0x38},
                       {"ui/play.balancing", 0x40},
                       {"ui/balancing.rootData", 0x20},
                       {"ui/balancing.waterChargeAmount", 0xfc}};
    // the UI frame's chain: UiApp -> app; app+0xd0 -> data; *data = state; state+0x38 -> play; play+0x40 -> registry;
    // registry+0x20 -> resource; resource+0xfc = 64 raw fuel units a charge
    std::memset(&g_mem, 0, sizeof g_mem);
    g_mem.ui_app = addr(g_mem.app);
    fake::symbols["ui/UiApp"] = addr(&g_mem.ui_app);
    put(g_mem.app, 0xd0, addr(g_mem.data));
    put(g_mem.data, 0, addr(g_mem.state));
    put(g_mem.state, 0x38, addr(g_mem.play));
    put(g_mem.play, 0x40, addr(g_mem.registry));
    put(g_mem.registry, 0x20, addr(g_mem.resource));
    put(g_mem.resource, 0xfc, uint32_t{64});
    put(g_mem.thumb, 0x18, addr(g_mem.record));
    fake::client = ClientNow{77, 3, 9000};
    fake::screen.frame = 500;
    fake::screen.ui_state = KILN_UI_STATE_PLAY;
}

KilnMidFn mid_at(const char* label) {
    for (const auto& m : fake::mids)
        if (m.label == label) return m.fn;
    return nullptr;
}
void draw_detail() {
    KilnRegisters r{};
    r.rcx = addr(g_mem.bar);
    r.rdi = addr(g_mem.thumb);
    if (KilnMidFn fn = mid_at("ui.values/DetailBarDraw")) fn(&r, nullptr);
}
void draw_slot() {
    KilnRegisters r{};
    r.rcx = addr(g_mem.bar);
    r.rbx = addr(g_mem.slot_view);
    if (KilnMidFn fn = mid_at("ui.values/SlotBarDraw")) fn(&r, nullptr);
}

struct Seen {  // what a provider was handed, and where
    KilnUiItemView view{};
    KilnUiBarValue in{};
    KilnUiProviderContext ctx{};
    uintptr_t view_at = 0, in_at = 0;
    int calls = 0;
};
KilnResult KILN_CALL observe(const KilnUiProviderContext* c, const KilnUiItemView* v, const KilnUiBarValue* in,
                             KilnUiBarEdit*, void* user) {
    auto* s = static_cast<Seen*>(user);
    s->view = *v;
    s->in = *in;
    s->ctx = *c;
    s->view_at = addr(v);
    s->in_at = addr(in);
    ++s->calls;
    return KILN_OK;
}
bool inside(uintptr_t a, const void* p, size_t n) { return a >= addr(p) && a < addr(p) + n; }

void bars_install_and_view() {
    prime_bars();
    const KilnOwner o = fake::owner("mod:bars");
    Seen seen;
    add_value(o, KUI_DETAIL, 0, &observe, &seen);
    add_value(o, KUI_DETAIL, 0xAA, &observe, &seen);
    CHECK(fake::mids.size() == 1 && fake::mids[0].target == 0x140c1401aull && fake::raws.empty(),
          "install: the first detail provider places one mid at DetailBarDraw, the second none (%zu)",
          fake::mids.size());
    fill_bar(0.0f, 0, 100);  // detail water: charges
    fill_view_bytes(g_mem.record, 0x5000, 3, 0xAA, 1, 17500, 0, 6400);
    std::memset(g_mem.record + 0x48, 0xEE, 0x180 - 0x48);  // the rest of ItemDetail's record is not an ItemView
    draw_detail();
    const KilnUiItemView& v = seen.view;
    CHECK(seen.calls == 2 && v.size == sizeof(KilnUiItemView) && v.item == 0xAA && v.inventory_page == 0x5000 &&
              v.slot_index == 3 && v.count == 1 && v.client_entity == 17500 && v.server_entity == 0 &&
              v.flags == (KUI_DETAIL_COPY | KUI_INVENTORY_SLOT | KUI_CLIENT_ENTITY),
          "detail view: the record's ItemView prefix, a client entity, no server entity (flags %u)", v.flags);
    CHECK(v.fuel == 0 && v.fuel_max == 6400 && v.units_per_charge == 64 && v.durability == 70 &&
              v.durability_max == 100 && v.level == 3 && v.rarity == 2,
          "detail view: raw fuel units widened from u16, the charge divisor through the frame's play (%u)",
          v.units_per_charge);
    CHECK(seen.in.kind == KUI_DETAIL && seen.in.current == 0 && seen.in.maximum == 100 && seen.in.fraction == 0.0f &&
              seen.in.label_is_override == 0,
          "detail input: the bar's own numbers (charges) and the game's label");
    CHECK(v.local_player == 77 && v.session == 3 && v.frame == 501 && seen.ctx.frame == 501 &&
              seen.ctx.client_step == 9000 && seen.ctx.session == 3 && v.screen.ui_state == KILN_UI_STATE_PLAY,
          "detail stamp: the frame being drawn (last completed + 1), the client session, step and local player");
    CHECK(!inside(seen.view_at, &g_mem, sizeof g_mem) && !inside(seen.in_at, &g_mem, sizeof g_mem),
          "pointers: a provider gets copies, never a game pointer");
    CHECK(fake::writes == 0 && get<uint32_t>(g_mem.bar, 8) == 100, "pass-through: nothing is written");
    // the slot: its own mid, installed by its own first provider
    Seen slot;
    add_value(o, KUI_SLOT, 0, &observe, &slot);
    CHECK(fake::mids.size() == 2 && fake::mids[1].target == 0x140c05895ull,
          "install: the slot kind places its own mid");
    fill_bar(0.5f, 3200, 6400);  // slot water: raw fuel units
    fill_view_bytes(g_mem.slot_view, 0x5000, 4, 0xBB, 1, 0, 3200, 6400);
    draw_slot();
    CHECK(slot.calls == 1 && slot.view.flags == KUI_INVENTORY_SLOT && slot.view.client_entity == 0 &&
              slot.view.count == 1 && slot.in.current == 3200 && slot.in.maximum == 6400 && slot.in.fraction == 0.5f,
          "slot view: a stack without a pide is a slot without a client entity; input in raw fuel units");
    // an unreadable record: no provider is called, nothing is written
    const int before = seen.calls;
    fake::unreadable.insert(addr(g_mem.record) + 0x10);
    draw_detail();
    CHECK(seen.calls == before && fake::writes == 0, "guard: an unreadable record is skipped");
    fake::unreadable.clear();
}

void bars_synthetic() {
    prime_bars();
    const KilnOwner o = fake::owner("mod:synthetic");
    Seen seen;
    add_value(o, KUI_DETAIL, 0, &observe, &seen);
    fill_bar(1.0f, 7, 7);
    fill_view_bytes(g_mem.record, 0, 0, 0xCC, 0, 0, 0, 0);  // the game's prefix for an item id alone
    draw_detail();
    const KilnUiItemView& v = seen.view;
    CHECK(seen.calls == 1 && v.item == 0xCC && v.flags == (KUI_DETAIL_COPY | KUI_SYNTHETIC) && v.client_entity == 0 &&
              v.server_entity == 0 && v.inventory_page == 0 && v.slot_index == 0 && v.count == 0,
          "synthetic: an item id with no slot, count or entity (flags %u)", v.flags);
    fill_view_bytes(g_mem.record, 0x5000, 0, 0xCC, 5, 0, 0, 0);  // a real stack without a pide
    draw_detail();
    CHECK(v.flags == (KUI_DETAIL_COPY | KUI_INVENTORY_SLOT) && v.count == 5 && v.client_entity == 0,
          "non-pide stack: an inventory slot without a client entity, not synthetic");
}

void bars_chain_writes() {
    prime_bars();
    const KilnOwner a = fake::owner("mod:a"), b = fake::owner("mod:b");
    Script s1, s2;
    s1.name = "a";
    s1.flags = KUI_CURRENT | KUI_FRACTION;
    s1.current = 5;
    s1.fraction = 0.25f;
    s2.name = "b";
    s2.flags = KUI_CURRENT;
    s2.current = 9;
    const KilnHandle h1 = add_value(a, KUI_DETAIL, 0, &scripted, &s1);
    const KilnHandle h2 = add_value(b, KUI_DETAIL, 0, &scripted, &s2);
    fill_bar(0.5f, 50, 100);
    fill_view_bytes(g_mem.record, 0x5000, 1, 0xAA, 1, 900, 3200, 6400);
    draw_detail();
    CHECK(get<uint32_t>(g_mem.bar, 4) == 9 && get<float>(g_mem.bar, 0) == 0.25f && get<uint32_t>(g_mem.bar, 8) == 100 &&
              s2.seen.current == 5 && s2.seen.fraction == 0.25f,
          "last provider wins: the second sees the first's output (current %u, fraction %.2f) and its CURRENT stands",
          get<uint32_t>(g_mem.bar, 4), get<float>(g_mem.bar, 0));
    CHECK(fake::writes == 2, "commit: only the changed fields are written (%zu writes)", fake::writes);
    // a refusal keeps its predecessor's output
    s2.flags = KUI_FRACTION | KUI_CURRENT;
    s2.fraction = 0.75f;
    s2.current = 11;
    s2.result = KILN_ERR_UNAVAILABLE;
    fill_bar(0.5f, 50, 100);
    draw_detail();
    CHECK(get<float>(g_mem.bar, 0) == 0.25f && get<uint32_t>(g_mem.bar, 4) == 5,
          "refusal: the refused edit is dropped, the earlier provider's stands");
    T()->unsubscribe(h1);
    // an invalid edit writes nothing
    const uint8_t* bar = g_mem.bar;
    uint8_t snapshot[sizeof g_mem.bar];
    struct Bad {
        uint32_t flags;
        float fraction;
        uint32_t current, maximum;
        KilnUiTextId label;
        const char* what;
    } bad[] = {{KUI_FRACTION, 1.5f, 0, 0, 0, "fraction 1.5"},
               {KUI_FRACTION, NAN, 0, 0, 0, "fraction NaN"},
               {KUI_FRACTION, -0.1f, 0, 0, 0, "fraction -0.1"},
               {KUI_CURRENT, 0, 0x80000000u, 0, 0, "detail current 2147483648"},
               {KUI_MAXIMUM, 0, 0, 0xFFFFFFFFu, 0, "detail maximum 4294967295"},
               {KUI_LABEL | KUI_GAME_LABEL, 0, 0, 0, 0, "LABEL and GAME_LABEL"},
               {KUI_LABEL, 0, 0, 0, 0x5554000000000001ull, "a foreign text id"},
               {0x20, 0, 0, 0, 0, "an unknown flag"}};
    int clean = 0;
    for (const Bad& x : bad) {
        T()->unsubscribe(h2);
        Script s;
        s.name = "bad";
        s.flags = x.flags | KUI_CURRENT;  // a valid field with the invalid one: the whole edit goes
        s.current = 1;
        if (x.flags & KUI_CURRENT) s.current = x.current;
        s.fraction = x.fraction;
        s.maximum = x.maximum;
        s.label = x.label;
        const KilnHandle h = add_value(b, KUI_DETAIL, 0, &scripted, &s);
        fill_bar(0.5f, 50, 100);
        std::memcpy(snapshot, bar, sizeof snapshot);
        const size_t w = fake::writes;
        draw_detail();
        const bool ok = s.calls == 1 && std::memcmp(snapshot, bar, sizeof snapshot) == 0 && fake::writes == w;
        if (!ok) std::printf("  (%s wrote)\n", x.what);
        clean += ok;
        T()->unsubscribe(h);
    }
    CHECK(clean == 8,
          "invalid edit: nothing written for %d of 8 (fraction out of range or NaN, detail numbers above "
          "Int32.MaxValue, both label bits, a foreign text id, an unknown flag)",
          clean);
    Script edge;
    edge.flags = KUI_CURRENT | KUI_MAXIMUM;
    edge.current = 0x7FFFFFFFu;
    edge.maximum = 0x7FFFFFFFu;
    add_value(b, KUI_DETAIL, 0, &scripted, &edge);
    fill_bar(0.5f, 50, 100);
    draw_detail();
    CHECK(get<uint32_t>(g_mem.bar, 4) == 0x7FFFFFFFu && get<uint32_t>(g_mem.bar, 8) == 0x7FFFFFFFu,
          "detail numbers: Int32.MaxValue itself is taken");
}

void bars_slot_zero() {
    prime_bars();
    const KilnOwner o = fake::owner("mod:slot");
    Seen seen;
    add_value(o, KUI_SLOT, 0, &observe, &seen);
    fill_bar(1.0f, 0, 0);  // fuel 0/0: the game draws it full
    fill_view_bytes(g_mem.slot_view, 0x5000, 0, 0xBB, 1, 600, 0, 0);
    uint8_t snapshot[sizeof g_mem.bar];
    std::memcpy(snapshot, g_mem.bar, sizeof snapshot);
    draw_slot();
    CHECK(seen.calls == 1 && seen.in.fraction == 1.0f && seen.in.current == 0 && seen.in.maximum == 0 &&
              seen.view.fuel == 0 && seen.view.fuel_max == 0,
          "slot 0/0: the provider is called with the full bar");
    CHECK(
        std::memcmp(snapshot, g_mem.bar, sizeof snapshot) == 0 && fake::writes == 0 && get<float>(g_mem.bar, 0) == 1.0f,
        "slot 0/0: a pass-through leaves it full, nothing written");
    Script label;
    label.flags = KUI_LABEL;  // no label on a slot
    add_value(o, KUI_SLOT, 0, &scripted, &label);
    draw_slot();
    CHECK(std::memcmp(snapshot, g_mem.bar, sizeof snapshot) == 0 && fake::writes == 0, "slot: a label edit is invalid");
}

void bars_labels() {
    prime_bars();
    const KilnOwner a = fake::owner("mod:label-a"), b = fake::owner("mod:label-b");
    Script s1;
    s1.intern = "Charges";
    s1.label_from_intern = true;
    s1.flags = KUI_LABEL;
    add_value(a, KUI_DETAIL, 0, &scripted, &s1);
    fill_bar(0.5f, 50, 100);
    fill_view_bytes(g_mem.record, 0x5000, 1, 0xAA, 1, 900, 0, 0);
    draw_detail();
    const auto written = get<text::GameText>(g_mem.bar, 0x38);
    std::string_view stored;
    text::bytes(s1.interned, &stored);
    CHECK(s1.intern_rc == KILN_OK && written.p == stored.data() && written.n == 7 &&
              written.fnv == text::fnv64("Charges", 7),
          "label: LABEL writes a GameText over the store's permanent bytes, not the provider's");
    Script s2;
    s2.flags = KUI_GAME_LABEL;
    const KilnHandle h2 = add_value(b, KUI_DETAIL, 0, &scripted, &s2);
    fill_bar(0.5f, 50, 100);
    const size_t w0 = fake::writes;
    draw_detail();
    const auto kept = get<text::GameText>(g_mem.bar, 0x38);
    CHECK(s2.seen.label_is_override == 1 && s2.seen.label_id == s1.interned && kept.p == kGameLabel.p &&
              kept.n == kGameLabel.n && kept.fnv == kGameLabel.fnv && fake::writes == w0,
          "label: GAME_LABEL after another provider's LABEL keeps the game's own text (nothing written)");
    T()->unsubscribe(h2);
    Script s3;
    s3.flags = KUI_LABEL;  // id 0: cleared
    add_value(b, KUI_DETAIL, 0, &scripted, &s3);
    fill_bar(0.5f, 50, 100);
    draw_detail();
    const auto cleared = get<text::GameText>(g_mem.bar, 0x38);
    CHECK(cleared.n == 0 && cleared.p != nullptr && cleared.fnv == text::fnv64("", 0),
          "label: LABEL with id 0 clears it to the empty text");
}

void bars_kinds_alone() {
    prime_bars();
    fake::symbols.erase("ui/DetailBarDraw");
    const KilnOwner o = fake::owner("mod:alone");
    auto r = reg_record();
    CHECK(T()->subscribe(o, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE && fake::rows_off.size() == 1 &&
              fake::rows_off[0] == "ui.values.detail",
          "kinds: a detail site that did not resolve turns ui.values.detail off");
    r = reg_record();
    CHECK(T()->subscribe(o, KUI_SLOT, 0, &pass, nullptr, &r) == KILN_OK && r.ok == 1 && fake::mids.size() == 1,
          "kinds: the slot kind still installs and registers");
    prime_bars();
    fake::constants.erase("ui/view.rarity");
    r = reg_record();
    CHECK(T()->subscribe(fake::owner("mod:alone2"), KUI_SLOT, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE &&
              fake::mids.empty(),
          "kinds: a missing view constant installs nothing");
    prime_bars();
    fake::rows.erase("ui.values.slot");  // held by the client gate
    r = reg_record();
    CHECK(T()->subscribe(fake::owner("mod:held"), KUI_SLOT, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE &&
              fake::mids.empty(),
          "gate: a held row never reaches game code");
}

// ===================================================================== S3: the player-UI update, HUD and held item
// Fake play data (the client's offsets) and a scripted "game update": the raw link's continuation runs a list of
// events (the loop storing the iterated entity, the two capture mids, a nested update) as the game's update would.
struct FakePlay {
    std::vector<uint8_t> b = std::vector<uint8_t>(0x3100, 0);
    std::vector<uint8_t> models;  // contiguous models of stride 0x8f70
    std::vector<std::vector<uint8_t>> views;
    uintptr_t at() { return addr(b.data()); }
    void entity(uint32_t e) { put(b.data(), 0x18, e); }
    void pair(uint32_t kind, uint32_t cur, uint32_t max) {
        static const size_t off[] = {0, 0, 0x2e40, 0x578, 0x584, 0x59c};
        put(b.data(), off[kind], cur);
        put(b.data(), off[kind] + 4, max);
    }
    std::pair<uint32_t, uint32_t> pair_of(uint32_t kind) {
        static const size_t off[] = {0, 0, 0x2e40, 0x578, 0x584, 0x59c};
        return {get<uint32_t>(b.data(), off[kind]), get<uint32_t>(b.data(), off[kind] + 4)};
    }
    // models: one per owner, each with its views (page, index, item, count, pide)
    struct V {
        uint32_t page;
        uint8_t index;
        uint32_t item, count, pide;
    };
    void set_models(const std::vector<std::pair<uint32_t, std::vector<V>>>& ms) {
        models.assign(ms.size() * 0x8f70 + 16, 0);
        views.clear();
        for (size_t m = 0; m < ms.size(); ++m) {
            uint8_t* model = models.data() + m * 0x8f70;
            put(model, 0, ms[m].first);
            auto& vb = views.emplace_back(ms[m].second.size() * 0x48 + 1, 0);
            for (size_t i = 0; i < ms[m].second.size(); ++i) {
                const V& v = ms[m].second[i];
                fill_view_bytes(vb.data() + i * 0x48, v.page, v.index, v.item, v.count, v.pide, 3200, 6400);
            }
            put(model, 0x2d8, addr(vb.data()));
            put(model, 0x2e0, static_cast<uint64_t>(ms[m].second.size()));
        }
        put(b.data(), 0x3060, addr(models.data()));
        put(b.data(), 0x3068, static_cast<uint64_t>(ms.size()));
    }
};

struct Event {
    enum Kind { Entity, Capture, Held, Nested } kind;
    FakePlay* play = nullptr;
    uint32_t value = 0;  // Entity: the entity; Held: the pide
    bool fuel = false;   // Held: rbx set
    const std::vector<Event>* nested = nullptr;
};
using UpdateHook = void (*)(void*);
UpdateHook g_hook = nullptr;
int g_original_calls = 0;

// The update's frame at a mid: the held stack's pide sits in the stack slot [rsp + ui/held.pide_stack] (0x58 on client
// 27054636, 0x60 on 26430625); edi is no longer the pide on 27054636 and is given a decoy here.
alignas(16) uint8_t g_frame[0x100];
int64_t g_pide_stack = 0x58;
void run_mid(const char* label, uintptr_t rsi, uintptr_t rdi, uintptr_t rbx, uint32_t pide = 0) {
    KilnRegisters r{};
    r.rsi = rsi;
    r.rdi = rdi;
    r.rbx = rbx;
    std::memset(g_frame, 0xee, sizeof g_frame);
    put(g_frame, static_cast<size_t>(g_pide_stack), uint64_t{pide});
    r.rsp = addr(g_frame);
    if (KilnMidFn fn = mid_at(label)) fn(&r, nullptr);
}
// The game's update as the raw link's continuation sees it.
void game_update(void* it) {
    ++g_original_calls;
    for (const Event& e : *static_cast<const std::vector<Event>*>(it)) {
        switch (e.kind) {
            case Event::Entity:
                e.play->entity(e.value);
                break;
            case Event::Capture:
                run_mid("ui.values/PlayerUiPlayCapture", e.play->at(), 0, 0);
                break;
            case Event::Held:
                run_mid("ui.values/HeldItemCapture", e.play->at(), 0xFFFFFFFF00000000ull | (e.value ^ 0x5a5a),
                        e.fuel ? 0x1000 : 0, e.value);
                break;
            case Event::Nested:
                g_hook(const_cast<std::vector<Event>*>(e.nested));
                break;
        }
    }
}
void update(const std::vector<Event>& script) { g_hook(const_cast<std::vector<Event>*>(&script)); }

uint8_t g_regbuf[0x40], g_resource[0x100];

void prime_update() {
    prime_bars();  // the view and charge constants, a clean registry
    using namespace kiln::uivalues;
    g_upd = {};
    g_base = false;
    g_hud = false;
    g_held = false;
    g_models = false;
    g_update_next = nullptr;
    g_stage.list.clear();
    g_stage.publish();
    g_held_missing_logged = false;
    for (uint32_t k = KUI_HELD; k <= KUI_MANA; ++k) set_installer(k, &install_update);
    fake::symbols["ui/PlayerUiUpdate"] = 0x1402b8430ull;
    fake::symbols["ui/PlayerUiPlayCapture"] = 0x1402b8c1eull;
    fake::symbols["ui/HeldItemCapture"] = 0x1402bbb70ull;
    const std::map<std::string, int64_t> c = {
        {"ui/play.localEntity", 0x18}, {"ui/play.health", 0x578},       {"ui/play.healthMax", 0x57c},
        {"ui/play.stamina", 0x584},    {"ui/play.staminaMax", 0x588},   {"ui/play.mana", 0x59c},
        {"ui/play.manaMax", 0x5a0},    {"ui/play.heldFuel", 0x2e40},    {"ui/play.heldFuelMax", 0x2e44},
        {"ui/play.models", 0x3060},    {"ui/play.modelsCount", 0x3068}, {"ui/model.owner", 0},
        {"ui/model.stride", 0x8f70},   {"ui/model.views", 0x2d8},       {"ui/model.viewsCount", 0x2e0},
        {"ui/held.pide_stack", 0x58}};
    for (const auto& [k, v] : c) fake::constants[k] = v;
    g_pide_stack = 0x58;
    put(g_regbuf, 0x20, addr(g_resource));
    put(g_resource, 0xfc, uint32_t{64});
    fake::client = ClientNow{77, 4, 12000};
    fake::screen.frame = 900;
    g_original_calls = 0;
}
// Installs the update (through a HUD or held registration) and hooks the scripted game behind the raw link.
bool arm() {
    for (const auto& r : fake::raws)
        if (r.label == "ui.values/PlayerUiUpdate") {
            g_hook = reinterpret_cast<UpdateHook>(r.fn);
            *r.original = reinterpret_cast<void*>(&game_update);
            return true;
        }
    return false;
}
void give_balancing(FakePlay& p) { put(p.b.data(), 0x40, addr(g_regbuf)); }

void update_install() {
    prime_update();
    const KilnOwner o = fake::owner("mod:hud");
    add_value(o, KUI_HEALTH, 0, &pass, nullptr);
    add_value(o, KUI_MANA, 0, &pass, nullptr);
    CHECK(fake::raws.size() == 1 && fake::raws[0].target == 0x1402b8430ull && fake::mids.size() == 1 &&
              fake::mids[0].target == 0x1402b8c1eull && arm(),
          "install: the HUD kinds place one raw link on PlayerUiUpdate and the play capture, once (%zu raw, %zu mid)",
          fake::raws.size(), fake::mids.size());
    add_value(o, KUI_HELD, 0, &pass, nullptr);
    CHECK(fake::raws.size() == 1 && fake::mids.size() == 2 && fake::mids[1].target == 0x1402bbb70ull,
          "install: the held kind adds only its own mid (HeldItemCapture)");
    prime_update();
    fake::rows.erase("ui.values.held");
    auto r = reg_record();
    CHECK(T()->subscribe(fake::owner("mod:x"), KUI_HELD, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE &&
              fake::raws.empty() && fake::mids.empty(),
          "gate: ui.values.held held -> UNAVAILABLE, nothing hooked");
    prime_update();
    fake::rows.erase("ui.values.hud");
    KilnHandle h = 0;
    CHECK(stage_subscribe(
              0, [](const Stage*, void*) {}, nullptr, &h) == KILN_ERR_UNAVAILABLE &&
              h == 0 && fake::raws.empty(),
          "stage: needs ui.values.hud (held: UNAVAILABLE, nothing hooked)");
    prime_update();
    fake::constants.erase("ui/play.manaMax");
    r = reg_record();
    CHECK(T()->subscribe(fake::owner("mod:y"), KUI_HEALTH, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE &&
              fake::raws.empty(),
          "install: a missing HUD constant turns ui.values.hud off before anything is hooked");
}

void update_hud() {
    prime_update();
    const KilnOwner o = fake::owner("mod:hud");
    Script health, stamina, mana;
    health.name = "health";
    health.flags = KUI_CURRENT | KUI_MAXIMUM;
    health.current = 37;
    health.maximum = 100;
    stamina.name = "stamina";
    mana.name = "mana";
    mana.flags = KUI_MAXIMUM;  // 0: an invalid HUD maximum
    add_value(o, KUI_HEALTH, 0, &scripted, &health);
    add_value(o, KUI_STAMINA, 0, &scripted, &stamina);
    add_value(o, KUI_MANA, 0, &scripted, &mana);
    arm();
    FakePlay p;
    p.entity(77);
    p.pair(KUI_HEALTH, 413, 500);
    p.pair(KUI_STAMINA, 80, 100);
    p.pair(KUI_MANA, 20, 40);
    update({{Event::Capture, &p}});
    CHECK(g_original_calls == 1 && p.pair_of(KUI_HEALTH) == std::make_pair(37u, 100u),
          "hud: the original runs once; health's provider writes the captured pair (%u/%u)",
          p.pair_of(KUI_HEALTH).first, p.pair_of(KUI_HEALTH).second);
    CHECK(health.seen.current == 413 && health.seen.maximum == 500 && std::fabs(health.seen.fraction - 0.826f) < 1e-3 &&
              health.view.local_player == 77 && health.view.item == 0 && health.view.frame == 900 &&
              health.view.session == 4,
          "hud: the input is the game's pair, the fraction derived; the view names the local player and the last "
          "completed frame");
    CHECK(stamina.calls == 1 && p.pair_of(KUI_STAMINA) == std::make_pair(80u, 100u) && mana.calls == 1 &&
              p.pair_of(KUI_MANA) == std::make_pair(20u, 40u) && fake::writes == 2,
          "hud: a pass-through and an invalid MAXIMUM 0 write nothing (%zu writes in all)", fake::writes);
    p.pair(KUI_MANA, 0, 0);
    const int mana_calls = mana.calls;
    update({{Event::Capture, &p}});
    CHECK(mana.calls == mana_calls, "hud: no callback for a pair whose game maximum is 0");
    fake::client.local_player = 0;
    const int calls = health.calls;
    update({{Event::Capture, &p}});
    CHECK(health.calls == calls && g_original_calls == 3, "hud: no local player -> nothing captured, no callback");
}

void update_entities() {
    prime_update();
    const KilnOwner o = fake::owner("mod:entities");
    Script health;
    health.flags = KUI_CURRENT;
    health.current = 1;
    add_value(o, KUI_HEALTH, 0, &scripted, &health);
    arm();
    FakePlay x, l, y;
    x.entity(5);
    l.entity(77);
    y.entity(6);
    for (FakePlay* p : {&x, &l, &y}) p->pair(KUI_HEALTH, 50, 60);
    update({{Event::Capture, &x}, {Event::Capture, &l}, {Event::Capture, &y}});
    CHECK(health.calls == 1 && l.pair_of(KUI_HEALTH).first == 1 && x.pair_of(KUI_HEALTH).first == 50 &&
              y.pair_of(KUI_HEALTH).first == 50,
          "entities: of three iterated entities, only the local player's play data is patched");
    // one play data reused for every iterated entity: the last one written is not the local player
    FakePlay shared;
    shared.pair(KUI_HEALTH, 50, 60);
    update({{Event::Entity, &shared, 5},
            {Event::Capture, &shared},
            {Event::Entity, &shared, 77},
            {Event::Capture, &shared},
            {Event::Entity, &shared, 6},
            {Event::Capture, &shared}});
    CHECK(health.calls == 1 && shared.pair_of(KUI_HEALTH).first == 50,
          "entities: play data that holds another entity after the update is not patched");
    update({{Event::Entity, &shared, 5},
            {Event::Capture, &shared},
            {Event::Entity, &shared, 77},
            {Event::Capture, &shared}});
    CHECK(health.calls == 2 && shared.pair_of(KUI_HEALTH).first == 1,
          "entities: the same play data ending on the local player is patched");
    FakePlay a, b;
    a.entity(77);
    b.entity(77);
    a.pair(KUI_HEALTH, 50, 60);
    b.pair(KUI_HEALTH, 50, 60);
    update({{Event::Capture, &a}, {Event::Capture, &b}});
    CHECK(health.calls == 2 && a.pair_of(KUI_HEALTH).first == 50 && b.pair_of(KUI_HEALTH).first == 50,
          "entities: two play datas claiming the local player -> ambiguous, nothing patched");
}

void update_recursion() {
    prime_update();
    const KilnOwner o = fake::owner("mod:nested");
    Script health, held;
    health.flags = KUI_CURRENT;
    health.current = 1;
    held.flags = KUI_CURRENT;
    held.current = 2;
    add_value(o, KUI_HEALTH, 0, &scripted, &health);
    add_value(o, KUI_HELD, 0, &scripted, &held);
    arm();
    FakePlay outer, inner;
    outer.entity(77);
    inner.entity(77);
    outer.pair(KUI_HEALTH, 300, 300);
    inner.pair(KUI_HEALTH, 200, 200);
    outer.pair(KUI_HELD, 3200, 6400);
    give_balancing(outer);
    outer.set_models({{77, {{0x5000, 0, 0xAA, 1, 17500}}}});
    const std::vector<Event> nested = {{Event::Capture, &inner}};
    update({{Event::Capture, &outer}, {Event::Nested, nullptr, 0, false, &nested}, {Event::Held, &outer, 17500, true}});
    CHECK(g_original_calls == 2 && health.calls == 2 && inner.pair_of(KUI_HEALTH).first == 1 &&
              outer.pair_of(KUI_HEALTH).first == 1,
          "recursion: the nested update patches its own capture, the outer update its own (calls %d)", health.calls);
    CHECK(held.calls == 1 && outer.pair_of(KUI_HELD).first == 2 && held.view.client_entity == 17500,
          "recursion: a capture made after the nested update returned still belongs to the outer one");
    CHECK(!kiln::uivalues::t_capture.active, "recursion: the thread's capture is idle again after the outer update");
}

void update_held() {
    prime_update();
    const KilnOwner o = fake::owner("mod:held");
    Script held;
    held.flags = KUI_CURRENT | KUI_MAXIMUM;
    held.current = 1;
    held.maximum = 4;
    add_value(o, KUI_HELD, 0, &scripted, &held);
    Script other;  // filtered to another item
    add_value(o, KUI_HELD, 0xBB, &scripted, &other);
    arm();
    FakePlay p;
    p.entity(77);
    give_balancing(p);
    p.pair(KUI_HELD, 3200, 6400);
    p.set_models({{77, {{0x5000, 0, 0xAA, 1, 17500}, {0x5000, 1, 0, 0, 0}, {0x5001, 2, 0xAB, 3, 0}}},
                  {99, {{0x6000, 0, 0xBB, 1, 17600}}}});
    update({{Event::Capture, &p}, {Event::Held, &p, 17500, true}});
    const KilnUiItemView& v = held.view;
    CHECK(held.calls == 1 && v.item == 0xAA && v.client_entity == 17500 &&
              v.flags == (KUI_INVENTORY_SLOT | KUI_CLIENT_ENTITY) && v.inventory_page == 0x5000 &&
              v.units_per_charge == 64 && v.fuel == 3200 && v.fuel_max == 6400 && held.seen.current == 3200 &&
              held.seen.maximum == 6400,
          "held: the held pide's view from the local inventory; the pair in raw fuel units (%d calls)", held.calls);
    CHECK(p.pair_of(KUI_HELD) == std::make_pair(1u, 4u) && other.calls == 0,
          "held: the pair is written; a provider for another item is not called");
    // a pide only in another owner's model (an open container): rejected, not invented
    p.pair(KUI_HELD, 3200, 6400);
    update({{Event::Capture, &p}, {Event::Held, &p, 17600, true}});
    CHECK(held.calls == 1 && other.calls == 0 && p.pair_of(KUI_HELD) == std::make_pair(3200u, 6400u) &&
              fake::logged("held stack's view was not found") == 1,
          "held: a held view missing from the local inventory -> no callback, nothing written");
    // two views with the pide naming different items: rejected
    p.set_models({{77, {{0x5000, 0, 0xAA, 1, 17500}, {0x5000, 1, 0xAC, 1, 17500}}}});
    update({{Event::Capture, &p}, {Event::Held, &p, 17500, true}});
    CHECK(held.calls == 1 && p.pair_of(KUI_HELD) == std::make_pair(3200u, 6400u),
          "held: two views of the pide with different items -> rejected");
    // nothing held: the game's no-item branch reaches the mid with pide 0 and no fuel, and the pair is 0/0
    p.set_models({{77, {{0x5000, 0, 0xAA, 1, 17500}}}});
    p.pair(KUI_HELD, 0, 0);
    update({{Event::Capture, &p}, {Event::Held, &p, 0, false}});
    update({{Event::Capture, &p}, {Event::Held, &p, 17500, true}});
    CHECK(held.calls == 1 && p.pair_of(KUI_HELD) == std::make_pair(0u, 0u),
          "held: no callback when the held maximum is 0 (nothing held, or a stack without fuel)");
    p.pair(KUI_HELD, 3200, 6400);
    update({{Event::Capture, &p}});
    CHECK(held.calls == 1, "held: no held capture in the update -> no callback");
    held.flags = KUI_MAXIMUM;
    held.maximum = 0;
    update({{Event::Capture, &p}, {Event::Held, &p, 17500, true}});
    CHECK(held.calls == 2 && p.pair_of(KUI_HELD) == std::make_pair(3200u, 6400u),
          "held: an edit with MAXIMUM 0 is invalid, nothing written");
}

struct StageLog {
    std::vector<std::string>* order = nullptr;
    Stage last{};
    std::vector<StageRow> rows;
    int calls = 0;
};
void stage_observer(const Stage* s, void* user) {
    auto* log = static_cast<StageLog*>(user);
    ++log->calls;
    log->last = *s;
    log->rows.assign(s->rows, s->rows + s->row_count);
    g_calls.order.push_back("stage");
}

void update_stage() {
    prime_update();
    const KilnOwner o = fake::owner("mod:stage");
    Script health;
    health.name = "health";
    health.flags = KUI_CURRENT;
    health.current = 37;
    StageLog log;
    KilnHandle h = 0;
    CHECK(stage_subscribe(0, &stage_observer, &log, &h) == KILN_OK && h != 0 && arm(),
          "stage: an observer installs the update hook (ui.values.hud available)");
    add_value(o, KUI_HEALTH, 0, &scripted, &health);
    FakePlay p;
    p.entity(77);
    p.pair(KUI_HEALTH, 413, 500);
    p.pair(KUI_STAMINA, 80, 100);
    p.pair(KUI_MANA, 20, 40);
    p.set_models(
        {{77, {{0x5001, 2, 0xAB, 3, 0}, {0x5000, 7, 0xAA, 1, 17500}, {0x5000, 1, 0, 0, 0}, {0x5000, 0, 0xAC, 5, 900}}},
         {99, {{0x6000, 0, 0xBB, 1, 17600}}}});
    g_calls.order.clear();
    update({{Event::Capture, &p}});
    const Stage& s = log.last;
    CHECK(log.calls == 1 && g_calls.order == (std::vector<std::string>{"stage", "health"}) &&
              p.pair_of(KUI_HEALTH).first == 37,
          "stage: delivered after the original, before the providers");
    CHECK(s.health == 413 && s.health_max == 500 && s.stamina == 80 && s.mana_max == 40 && s.local_player == 77 &&
              s.session == 4 && s.step == 12000 && s.capture_ms == fake::ticks &&
              s.available == (kStageVitals | kStageInventory),
          "stage: the game's original pairs, tagged with the client session and step");
    CHECK(log.rows.size() == 3 && s.rows_total == 3 && log.rows[0].slot_index == 0 && log.rows[0].item == 0xAC &&
              log.rows[0].count == 5 && log.rows[0].pide == 900 && log.rows[1].slot_index == 7 &&
              log.rows[1].pide == 17500 && log.rows[2].inventory_page == 0x5001 && log.rows[0].holder == 77,
          "stage: the local player's own nonempty slots sorted by (page, index), no container's (%zu rows)",
          log.rows.size());
    std::vector<FakePlay::V> many;
    for (uint32_t i = 0; i < 600; ++i) many.push_back({0x7000 + i / 8, static_cast<uint8_t>(i % 8), 0xAA, 1, 0});
    p.set_models({{77, many}});
    update({{Event::Capture, &p}});
    CHECK(log.calls == 2 && log.last.rows_total == 600 && log.last.row_count == 512 &&
              log.rows.back().inventory_page == 0x7000 + 511 / 8,
          "stage: 600 slots -> the first 512 rows and rows_total 600");
    fake::constants.clear();  // unchanged layout: the update keeps what it loaded
    CHECK(stage_unsubscribe(h) == KILN_OK && stage_unsubscribe(h) == KILN_ERR_NOT_FOUND, "stage: unsubscribe once");
    update({{Event::Capture, &p}});
    CHECK(log.calls == 2, "stage: no call after unsubscribe");
    prime_update();
    const KilnOwner gone = fake::owner("mod:gone");
    StageLog log2;
    stage_subscribe(gone, &stage_observer, &log2, &h);
    arm();
    fake::revoke(gone);
    FakePlay q;
    q.entity(77);
    q.pair(KUI_HEALTH, 1, 2);
    update({{Event::Capture, &q}});
    CHECK(log2.calls == 0 && g_stage_count == 0, "stage: a retired owner's observer is dropped");
}

// ======================================================================================= S4: change publication
struct Changes {
    std::vector<KilnUiValueChange> got;
    std::vector<std::string> labels;
    int throws = 0;
};
void KILN_CALL on_change(const KilnUiValueChange* c, void* user) {
    auto* ch = static_cast<Changes*>(user);
    if (ch->throws > 0) {
        --ch->throws;
        throw std::runtime_error("subscriber bug");
    }
    ch->got.push_back(*c);
    ch->labels.emplace_back(c->after_label.ptr ? std::string(c->after_label.ptr, c->after_label.len) : "");
}
KilnUiItemView slot_view(uint32_t page, uint32_t index, uint32_t item, uint32_t entity, uint64_t session = 1) {
    KilnUiItemView v{};
    v.size = sizeof v;
    v.flags = KUI_INVENTORY_SLOT | (entity ? KUI_CLIENT_ENTITY : 0u);
    v.local_player = 77;
    v.inventory_page = page;
    v.slot_index = index;
    v.item = item;
    v.client_entity = entity;
    v.session = session;
    v.screen.ui_state = KILN_UI_STATE_PLAY;
    v.screen.hud_screen = 9;
    return v;
}
size_t count_kind(const Changes& c, uint32_t kind) {
    size_t n = 0;
    for (const auto& x : c.got) n += x.change_kind == kind;
    return n;
}

void changes_basics() {
    fake::reset();
    fake::client.session = 1;
    const KilnOwner o = fake::owner("mod:changes");
    add_value(o, KUI_SLOT, 0, &pass, nullptr);  // a value provider: the registry is not empty
    Changes ch;
    auto r = reg_record();
    CHECK(T()->subscribe_changes(0, &on_change, &ch, &r) == KILN_ERR_INVALID_ARGUMENT &&
              T()->subscribe_changes(o, nullptr, &ch, &r) == KILN_ERR_INVALID_ARGUMENT,
          "changes: owner 0 or no callback -> INVALID_ARGUMENT");
    fake::frames_ok = false;
    CHECK(T()->subscribe_changes(o, &on_change, &ch, &r) == KILN_ERR_UNAVAILABLE && !changes_wanted(),
          "changes: no game UI frame callback (kiln.ui missing) -> UNAVAILABLE");
    fake::frames_ok = true;
    CHECK(T()->subscribe_changes(o, &on_change, &ch, &r) == KILN_OK && r.ok == 1 && changes_wanted() &&
              active("mod:changes") == 2,
          "changes: registered, counted in the mod's quota");
    const auto v = slot_view(0x5000, 1, 0xAA, 900);
    publish_value(KUI_SLOT, v, game_value(KUI_SLOT, 0.5f, 1, 2));
    publish_value(KUI_SLOT, v, game_value(KUI_SLOT, 0.25f, 1, 2));  // the last occurrence of the frame wins
    fake::end_frame(10);
    CHECK(ch.got.size() == 1 && ch.got[0].change_kind == KUI_ADDED && !ch.got[0].has_before && ch.got[0].has_after &&
              ch.got[0].after.fraction == 0.25f && ch.got[0].frame == 10 &&
              ch.got[0].identity.inventory_page == 0x5000 && ch.got[0].identity.slot_index == 1 &&
              ch.got[0].identity.client_entity == 900 && ch.got[0].identity.hud_screen == 9 &&
              ch.got[0].identity.local_player == 77,
          "changes: first value -> Added (no before), the frame's last occurrence, the slot identity");
    publish_value(KUI_SLOT, v, game_value(KUI_SLOT, 0.25f, 1, 2));
    fake::end_frame(11);
    CHECK(ch.got.size() == 1, "changes: the same value again -> nothing");
    publish_value(KUI_SLOT, v, game_value(KUI_SLOT, 0.75f, 1, 2));
    fake::end_frame(12);
    CHECK(ch.got.size() == 2 && ch.got[1].change_kind == KUI_UPDATED && ch.got[1].before.fraction == 0.25f &&
              ch.got[1].after.fraction == 0.75f,
          "changes: a different value -> Updated with before and after");
    fake::end_frame(13);  // absent once
    CHECK(ch.got.size() == 2, "changes: absent for one completed frame -> still there");
    fake::end_frame(14);  // absent twice
    CHECK(ch.got.size() == 3 && ch.got[2].change_kind == KUI_REMOVED && ch.got[2].has_before && !ch.got[2].has_after &&
              ch.got[2].before.fraction == 0.75f,
          "changes: absent for two completed frames -> Removed (no after)");
    // a synthetic detail groups by kind, session, screen and item
    KilnUiItemView syn{};
    syn.size = sizeof syn;
    syn.flags = KUI_DETAIL_COPY | KUI_SYNTHETIC;
    syn.item = 0xCC;
    syn.local_player = 77;
    syn.session = 1;
    publish_value(KUI_DETAIL, syn, game_value(KUI_DETAIL, 1, 7, 7));
    fake::end_frame(15);
    const auto& id = ch.got.back().identity;
    CHECK(ch.got.back().change_kind == KUI_ADDED && id.synthetic_group == 1 && id.item == 0xCC &&
              id.local_player == 0 && id.inventory_page == 0 && id.client_entity == 0,
          "changes: a synthetic detail's identity is its item and screen only (synthetic_group 1)");
}

void changes_reset_and_hud() {
    fake::reset();
    fake::client.session = 1;
    const KilnOwner o = fake::owner("mod:changes");
    const KilnHandle provider = add_value(o, KUI_SLOT, 0, &pass, nullptr);
    Changes ch;
    auto r = reg_record();
    T()->subscribe_changes(o, &on_change, &ch, &r);
    for (uint32_t i = 0; i < 20; ++i)
        publish_value(KUI_SLOT, slot_view(0x5000, i, 0xAA, 0), game_value(KUI_SLOT, 1, 0, 0));
    fake::end_frame(1);
    CHECK(count_kind(ch, KUI_ADDED) == 20, "reset: 20 identities added");
    ch.got.clear();
    fake::client.session = 2;  // the world was left and another joined
    fake::end_frame(2);
    CHECK(ch.got.size() == 1 && ch.got[0].change_kind == KUI_RESET && ch.got[0].reason == KUI_RESET_WORLD &&
              ch.got[0].old_session == 1 && ch.got[0].new_session == 2 && !ch.got[0].has_before && !ch.got[0].has_after,
          "reset: a session change -> one Reset (world, old and new session), not 20 Removed (%zu records)",
          ch.got.size());
    fake::end_frame(3);
    fake::end_frame(4);
    CHECK(ch.got.size() == 1, "reset: the cleared cache removes nothing later");
    // the last value provider goes: one Reset (registry)
    publish_value(KUI_SLOT, slot_view(0x5000, 0, 0xAA, 0, 2), game_value(KUI_SLOT, 1, 0, 0));
    fake::end_frame(5);
    T()->unsubscribe(provider);
    ch.got.clear();
    fake::end_frame(6);
    CHECK(ch.got.size() == 1 && ch.got[0].change_kind == KUI_RESET && ch.got[0].reason == KUI_RESET_REGISTRY,
          "reset: the last value provider removed -> one Reset (registry)");

    // HUD and held values count player-UI updates, not frames, for absence
    fake::reset();
    fake::client.session = 1;
    const KilnOwner h = fake::owner("mod:hud");
    add_value(h, KUI_HEALTH, 0, &pass, nullptr);
    Changes hud;
    r = reg_record();
    T()->subscribe_changes(h, &on_change, &hud, &r);
    KilnUiItemView hv{};
    hv.size = sizeof hv;
    hv.local_player = 77;
    hv.session = 1;
    hv.screen.hud_screen = 4;  // not part of a HUD identity
    publish_value(KUI_HEALTH, hv, game_value(KUI_HEALTH, 0.5f, 50, 100));
    update_done();
    fake::end_frame(1);
    for (uint64_t f = 2; f < 8; ++f) fake::end_frame(f);  // frames without a player-UI update
    CHECK(hud.got.size() == 1 && hud.got[0].change_kind == KUI_ADDED && hud.got[0].identity.hud_screen == 0 &&
              hud.got[0].identity.local_player == 77,
          "hud: frames without an update remove nothing; the identity is kind, session, local player");
    update_done();
    fake::end_frame(8);
    update_done();
    fake::end_frame(9);
    CHECK(hud.got.size() == 2 && hud.got[1].change_kind == KUI_REMOVED, "hud: two updates without it -> Removed");
}

void changes_eviction_and_faults() {
    fake::reset();
    fake::client.session = 1;
    const KilnOwner o = fake::owner("mod:many");
    add_value(o, KUI_SLOT, 0, &pass, nullptr);
    Changes ch;
    auto r = reg_record();
    T()->subscribe_changes(o, &on_change, &ch, &r);
    // 4096 identities (pages 1..4096) staged in frame 1; all but pages 7 and 9 again in frames 2 and 3
    for (uint32_t p = 1; p <= 4096; ++p)
        publish_value(KUI_SLOT, slot_view(p, 0, 0xAA, 0), game_value(KUI_SLOT, 1, 0, 0));
    fake::end_frame(1);
    for (uint32_t p = 1; p <= 4096; ++p)
        if (p != 7 && p != 9) publish_value(KUI_SLOT, slot_view(p, 0, 0xAA, 0), game_value(KUI_SLOT, 1, 0, 0));
    fake::end_frame(2);
    ch.got.clear();
    for (uint32_t p = 1; p <= 4096; ++p)
        if (p != 7 && p != 9) publish_value(KUI_SLOT, slot_view(p, 0, 0xAA, 0), game_value(KUI_SLOT, 1, 0, 0));
    publish_value(KUI_SLOT, slot_view(5000, 0, 0xAB, 0), game_value(KUI_SLOT, 1, 0, 0));
    publish_value(KUI_SLOT, slot_view(5001, 0, 0xAB, 0), game_value(KUI_SLOT, 1, 0, 0));
    fake::end_frame(3);
    std::vector<uint32_t> evicted;
    for (const auto& c : ch.got)
        if (c.change_kind == KUI_EVICTED) evicted.push_back(c.identity.inventory_page);
    CHECK(evicted == (std::vector<uint32_t>{7, 9}) && count_kind(ch, KUI_ADDED) == 2,
          "eviction: a full cache evicts the least recently seen, the smaller key first (%zu evicted)", evicted.size());
    // a subscriber that throws five times in a row is removed
    Changes bad;
    bad.throws = 100;
    r = reg_record();
    T()->subscribe_changes(o, &on_change, &bad, &r);
    for (uint64_t f = 4; f < 12; ++f) {
        publish_value(KUI_SLOT, slot_view(1, 0, 0xAA, 0), game_value(KUI_SLOT, (f % 2) ? 0.5f : 0.25f, 0, 0));
        fake::end_frame(f);
    }
    CHECK(bad.throws == 95 && fake::logged("removed after 5 faults") == 1,
          "faults: a change subscriber that throws five times in a row is removed (%d calls)", 100 - bad.throws);
    // labels: the record carries the store's bytes
    KilnUiTextId id = 0;
    text::intern("mod:many", "Charges", &id);
    KilnUiBarValue lv = game_value(KUI_DETAIL, 1, 1, 1);
    lv.label_is_override = 1;
    lv.label_id = id;
    add_value(o, KUI_DETAIL, 0, &pass, nullptr);
    ch.got.clear();
    ch.labels.clear();
    publish_value(KUI_DETAIL, slot_view(0x5000, 3, 0xAA, 0), lv);
    fake::end_frame(20);
    std::string label;
    for (size_t i = 0; i < ch.got.size(); ++i)
        if (ch.got[i].change_kind == KUI_ADDED && ch.got[i].identity.kind == KUI_DETAIL) label = ch.labels[i];
    CHECK(label == "Charges", "labels: an Added record carries the label's bytes");
}

void changes_from_the_bars() {
    prime_bars();
    fake::client.session = 3;
    const KilnOwner o = fake::owner("mod:bars-changes");
    Script s;
    s.flags = KUI_FRACTION;
    s.fraction = 0.25f;
    add_value(o, KUI_SLOT, 0, &scripted, &s);
    Changes ch;
    auto r = reg_record();
    T()->subscribe_changes(o, &on_change, &ch, &r);
    fill_bar(1.0f, 0, 0);
    fill_view_bytes(g_mem.slot_view, 0x5000, 2, 0xBB, 1, 600, 0, 0);
    draw_slot();
    draw_slot();
    fake::end_frame(501);
    CHECK(ch.got.size() == 1 && ch.got[0].change_kind == KUI_ADDED && ch.got[0].after.fraction == 0.25f &&
              ch.got[0].identity.client_entity == 600 && ch.got[0].identity.session == 3,
          "bars: a drawn slot publishes the provider's final value once per frame");
}

// ============================================================================================ S5: visible slots
// A scripted game UI frame: the frame link's continuation draws slots through the ItemSlot link; each slot's own
// continuation calls the geometry mid (rax -> inner xywh, r15 = descriptor), may draw a nested slot, then writes the
// 0x20-byte result (outer xywh + 16 state bytes).
struct FakeSlot {
    float outer[4] = {10, 20, 80, 80};
    float inner[4] = {12, 22, 76, 76};
    uint8_t state[16] = {1, 0, 0, 1};
    bool geometry = true;
    struct FakeSlotDesc* nested = nullptr;  // drawn inside this one, before its geometry
};
struct FakeSlotDesc {
    uintptr_t view = 0;  // descriptor +0: the ItemView
    FakeSlot* slot = nullptr;
    uint8_t view_bytes[0x48] = {};
};
using SlotHookFn = void* (*)(void*, void*, const void*, void*);
using FrameHookFn = void (*)(void*, void*);
SlotHookFn g_slot_hook = nullptr;
FrameHookFn g_frame_hook = nullptr;
std::vector<FakeSlotDesc*> g_frame_script;
uint8_t g_system[0x100];  // the UI system: canvas +0x30/+0x34, viewport +0x38, ppu +0x48; sys10 = system + 0x10

void* game_item_slot(void* out, void* descriptor, const void*, void*) {
    auto* d = static_cast<FakeSlotDesc*>(descriptor);
    if (d->slot->nested) {
        uint8_t inner_out[0x20];
        g_slot_hook(inner_out, d->slot->nested, nullptr, nullptr);
    }
    if (d->slot->geometry) {
        KilnRegisters r{};
        r.rax = addr(d->slot->inner);
        r.r15 = addr(d);
        if (KilnMidFn fn = mid_at("ui.values/SlotGeometry")) fn(&r, nullptr);
    }
    std::memcpy(out, d->slot->outer, 16);
    std::memcpy(static_cast<uint8_t*>(out) + 0x10, d->slot->state, 16);
    return out;
}
void game_frame(void*, void*) {
    for (FakeSlotDesc* d : g_frame_script) {
        uint8_t out[0x20];
        g_slot_hook(out, d, nullptr, nullptr);
    }
}
void ui_frame(uint64_t frame) {
    fake::screen.frame = frame;  // kiln.ui publishes its screen inside the chain
    g_frame_hook(g_system + 0x10, nullptr);
}
std::deque<FakeSlotDesc> g_descs;  // owns every descriptor a test made (stable addresses)
FakeSlotDesc* desc(FakeSlot* slot, uint32_t page, uint8_t index, uint32_t item, uint32_t pide) {
    auto* d = &g_descs.emplace_back();
    d->slot = slot;
    fill_view_bytes(d->view_bytes, page, index, item, item ? 1 : 0, pide, 0, 0);
    d->view = addr(d->view_bytes);
    return d;
}

FakePlay g_slots_play;
void prime_slot_layout();
void prime_slots() {
    prime_bars();  // view constants, the UiApp chain (app -> data -> state -> play)
    prime_slot_layout();
}
// The slot capture's own symbols, constants and models, on top of whatever environment is primed (no reset).
void prime_slot_layout() {
    set_installer(kListSlots, &kiln::uivalues::install_slots);
    fake::rows.insert("ui.screens");
    fake::symbols["ui/ItemSlot"] = 0x140c046c0ull;
    fake::symbols["ui/SlotGeometry"] = 0x140c05433ull;
    fake::symbols["ui/GameUiFrame"] = 0x140bd0f90ull;
    const std::map<std::string, int64_t> c = {
        {"ui/slot.resultBytes", 0x20}, {"ui/slot.hoverCandidate", 0x10}, {"ui/sys.frame_arg", 0x10},
        {"ui/sys.canvas_w", 0x30},     {"ui/sys.canvas_h", 0x34},        {"ui/sys.viewport", 0x38},
        {"ui/sys.px_per_unit", 0x48},  {"ui/play.models", 0x3060},       {"ui/play.modelsCount", 0x3068},
        {"ui/model.owner", 0},         {"ui/model.stride", 0x8f70},      {"ui/model.views", 0x2d8},
        {"ui/model.viewsCount", 0x2e0}};
    for (const auto& [k, v] : c) fake::constants[k] = v;
    std::memset(g_system, 0, sizeof g_system);
    put(g_system, 0x30, 1920.0f);
    put(g_system, 0x34, 1080.0f);
    put(g_system, 0x38, 0.0f);
    put(g_system, 0x3c, 0.0f);
    put(g_system, 0x40, 2560.0f);
    put(g_system, 0x44, 1440.0f);
    put(g_system, 0x48, 1.3333f);
    put(g_mem.state, 0x38, g_slots_play.at());  // the frame's play data has the inventory models
    g_slots_play.set_models({{77, {{0x5000, 0, 0xAA, 1, 900}, {0x5001, 0, 0, 0, 0}}}, {99, {{0x6000, 0, 0xBB, 1, 0}}}});
    fake::client = ClientNow{77, 5, 100};
    g_frame_script.clear();
}
bool arm_slots() {
    for (const auto& r : fake::raws) {
        if (r.label == "ui.values/ItemSlot") {
            g_slot_hook = reinterpret_cast<SlotHookFn>(r.fn);
            *r.original = reinterpret_cast<void*>(&game_item_slot);
        }
        if (r.label == "ui.values/GameUiFrame") {
            g_frame_hook = reinterpret_cast<FrameHookFn>(r.fn);
            *r.original = reinterpret_cast<void*>(&game_frame);
        }
    }
    return g_slot_hook && g_frame_hook;
}
struct SlotsBuffer {
    KilnUiSlotsFrame frame{};
    std::vector<KilnUiVisibleSlotV2> slots;
    uint32_t required = 0;
    KilnResult rc = KILN_ERR_INTERNAL;
};
SlotsBuffer copy(KilnOwner o, uint32_t capacity, uint64_t session = 0, uint64_t frame = 0) {
    SlotsBuffer b;
    b.frame.size = sizeof b.frame;
    b.slots.assign(capacity + 1, KilnUiVisibleSlotV2{});
    for (auto& s : b.slots) {
        std::memset(&s, 0xAB, sizeof s);  // a record that was not written keeps this
        s.size = sizeof s;
    }
    b.rc = T()->copy_slots(o, session, frame, &b.frame, reinterpret_cast<KilnUiVisibleSlot*>(b.slots.data()), capacity, &b.required);
    return b;
}
struct SlotsSeen {
    std::vector<KilnUiSlotsFrame> frames;
    std::vector<uint32_t> counts;
};
void KILN_CALL on_slots(const KilnUiSlotsFrame* f, const KilnUiVisibleSlot*, uint32_t n, void* user) {
    auto* s = static_cast<SlotsSeen*>(user);
    s->frames.push_back(*f);
    s->counts.push_back(n);
}

void slots_basics() {
    prime_slots();
    const KilnOwner o = fake::owner("mod:slots");
    uint32_t req = 0;
    KilnUiSlotsFrame fr{};
    fr.size = sizeof fr;
    fake::rows.erase("ui.slots.inspect");  // held by the client gate
    CHECK(T()->copy_slots(o, 0, 0, &fr, nullptr, 0, &req) == KILN_ERR_UNAVAILABLE && fake::raws.empty(),
          "slots: ui.slots.inspect held -> UNAVAILABLE, nothing hooked");
    fake::rows.insert("ui.slots.inspect");
    CHECK(T()->copy_slots(o, 0, 0, &fr, nullptr, 0, &req) == KILN_OK && fr.ok == 0 && fr.reason == KUI_NO_FRAME,
          "slots: before the first frame -> KUI_NO_FRAME");
    CHECK(fake::mids.size() == 1 && fake::raws.size() == 2 && arm_slots() && fake::raws[1].priority == 100 &&
              fake::raws[0].priority == 0,
          "install: the geometry mid, the ItemSlot link and the frame link at +100 (outside kiln.ui's)");
    SlotsSeen seen;
    auto r = reg_record();
    CHECK(T()->subscribe_slots(o, &on_slots, &seen, &r) == KILN_OK && r.ok == 1, "slots: subscribe_slots registered");
    FakeSlot a, b, c;
    b.outer[2] = 0;    // zero width: no outer rect
    c.inner[1] = NAN;  // non-finite: no inner rect
    c.geometry = true;
    g_frame_script = {desc(&a, 0x5000, 0, 0xAA, 900), desc(&b, 0x5001, 3, 0, 0), desc(&c, 0x6000, 0, 0xBB, 0)};
    ui_frame(700);
    auto got = copy(o, 8);
    const KilnUiVisibleSlotV2* s = got.slots.data();
    CHECK(got.rc == KILN_OK && got.frame.ok == 1 && got.frame.count == 3 && got.required == 3 &&
              got.frame.frame == 700 && got.frame.session == 5 && got.frame.local_player == 77 &&
              got.frame.capture_ms == fake::ticks && got.frame.transform_flags == KUI_VIEWPORT &&
              got.frame.canvas_width == 1920.0f && got.frame.viewport_px.width == 2560.0f,
          "copy: a whole completed frame, its metadata and the viewport transform (no pixel mapping before 05a-c5)");
    CHECK(s[0].occurrence == 0 && s[0].inventory_page == 0x5000 && s[0].item == 0xAA && s[0].client_entity == 900 &&
              s[0].outer_ui.width == 80 && s[0].inner_ui.x == 12 && s[0].native_state[0] == 1 &&
              s[0].available == (KUI_OUTER_RECT | KUI_INNER_RECT | KUI_NATIVE_STATE | KUI_VIEWPORT | KUI_ITEM_VALUES) &&
              s[0].size == sizeof(KilnUiVisibleSlotV2) && sizeof(KilnUiVisibleSlotV2) == 120 &&
              offsetof(KilnUiVisibleSlotV2, level) == 112,
          "copy: the slot record: identity, outer and inner rectangles, the state bytes");
    CHECK(s[0].level == 3 && s[0].rarity == 2 && (s[2].available & KUI_ITEM_VALUES) && s[2].level == 3 &&
              s[2].rarity == 2 && !(s[1].available & KUI_ITEM_VALUES) && s[1].level == 0 && s[1].rarity == 0,
          "values (dev.30.5): the item's level and rarity as the view gave them; an empty slot has neither");
    CHECK(!(s[1].available & KUI_OUTER_RECT) && (s[1].available & KUI_INNER_RECT) && s[1].slot_index == 3 &&
              s[1].item == 0 && !(s[2].available & KUI_INNER_RECT) && (s[2].available & KUI_OUTER_RECT) &&
              s[2].item == 0xBB,
          "rects: zero width clears the outer bit, a NaN the inner bit; identity and the other rect stay (empty "
          "slots too)");
    CHECK(got.slots[3].size == sizeof(KilnUiVisibleSlotV2) && got.slots[3].occurrence == 0xABABABAB,
          "copy: nothing written past the frame's count");
    CHECK(seen.counts == (std::vector<uint32_t>{3}) && seen.frames[0].frame == 700,
          "subscribe: one publication after the frame");

    // a small buffer: metadata and required, no record
    auto small = copy(o, 2);
    CHECK(small.rc == KILN_ERR_BUFFER_TOO_SMALL && small.required == 3 && small.frame.count == 3 &&
              small.frame.frame == 700 && small.slots[0].occurrence == 0xABABABAB &&
              small.slots[1].occurrence == 0xABABABAB,
          "copy: capacity 2 for 3 -> BUFFER_TOO_SMALL with the metadata and required 3, no record written");
    // stale ids: the last two frames are kept
    ui_frame(701);
    CHECK(copy(o, 8, 5, 700).frame.ok == 1, "copy: the previous frame by its ids");
    ui_frame(702);
    auto stale = copy(o, 8, 5, 700);
    CHECK(stale.rc == KILN_OK && stale.frame.ok == 0 && stale.frame.reason == KUI_STALE_FRAME &&
              stale.slots[0].occurrence == 0xABABABAB,
          "copy: a frame older than the last two -> KUI_STALE_FRAME, no record");
    CHECK(copy(o, 8, 4, 702).frame.reason == KUI_STALE_FRAME,
          "copy: the right frame number of another session is stale");
}

// Since 0.2.0-dev.32.16 the ItemSlot result's size is the build's (sigdb ui/slot.resultBytes), not a size of Kiln's: a
// build with a larger result installs; state bytes that overlap the rect or leave the result refuse.
void slots_result_from_build() {
    prime_slots();
    fake::constants["ui/slot.resultBytes"] = 0x30;
    fake::constants["ui/slot.hoverCandidate"] = 0x20;
    const KilnOwner o = fake::owner("mod:slots-result");
    uint32_t req = 0;
    KilnUiSlotsFrame fr{};
    fr.size = sizeof fr;
    CHECK(T()->copy_slots(o, 0, 0, &fr, nullptr, 0, &req) == KILN_OK && fake::mids.size() == 1 && fake::raws.size() == 2,
          "slots: a 0x30-byte result with its state at +0x20 (the build's sizes) installs");
    prime_slots();
    fake::constants["ui/slot.hoverCandidate"] = 8;  // inside the rect
    const KilnOwner p = fake::owner("mod:slots-result2");
    CHECK(T()->copy_slots(p, 0, 0, &fr, nullptr, 0, &req) != KILN_OK || fake::raws.empty(),
          "slots: state bytes that overlap the rect: refused, nothing hooked");
}

void slots_budget_and_nesting() {
    prime_slots();
    const KilnOwner o = fake::owner("mod:slots");
    uint32_t req = 0;
    KilnUiSlotsFrame fr{};
    fr.size = sizeof fr;
    T()->copy_slots(o, 0, 0, &fr, nullptr, 0, &req);
    arm_slots();
    SlotsSeen seen;
    auto r = reg_record();
    T()->subscribe_slots(o, &on_slots, &seen, &r);
    FakeSlot one;
    auto* d = desc(&one, 0x5000, 0, 0xAA, 900);
    g_frame_script.assign(4097, d);
    ui_frame(800);
    auto over = copy(o, 8);
    CHECK(over.rc == KILN_OK && over.frame.ok == 0 && over.frame.reason == KUI_FRAME_BUDGET && over.frame.count == 0 &&
              over.required == 0 && over.slots[0].occurrence == 0xABABABAB && seen.counts.back() == 0,
          "budget: 4097 slot draws -> KUI_FRAME_BUDGET, no partial list (subscriber gets 0)");
    g_frame_script.assign(4096, d);
    ui_frame(801);
    CHECK(copy(o, 4096).frame.count == 4096, "budget: 4096 draws are a whole frame");
    // nested: the outer slot's geometry comes after the inner slot was drawn
    FakeSlot outer, inner;
    outer.inner[0] = 111;
    inner.inner[0] = 222;
    auto* in = desc(&inner, 0x5000, 1, 0xAB, 901);
    outer.nested = in;
    g_frame_script = {desc(&outer, 0x5000, 0, 0xAA, 900)};
    ui_frame(802);
    auto nest = copy(o, 4);
    CHECK(nest.frame.count == 2 && nest.slots[0].item == 0xAB && nest.slots[0].inner_ui.x == 222 &&
              nest.slots[1].item == 0xAA && nest.slots[1].inner_ui.x == 111 &&
              (nest.slots[1].available & KUI_INNER_RECT),
          "nesting: a slot drawn inside another gets its own geometry; the outer one keeps its own after it");
}

// dev.30.5 (#121): a chest screen's slots carry the server's item entity when kiln.ui's target is their holder
void slots_chest_server_entity() {
    prime_slots();
    const KilnOwner o = fake::owner("mod:chest-ids");
    uint32_t req = 0;
    KilnUiSlotsFrame fr{};
    fr.size = sizeof fr;
    T()->copy_slots(o, 0, 0, &fr, nullptr, 0, &req);
    arm_slots();
    g_slots_play.set_models({{77, {{0x5000, 0, 0xAA, 1, 900}}}, {99, {{0x6000, 0, 0xBB, 1, 950}, {0x6001, 0, 0, 0, 0}}}});
    FakeSlot a;
    g_frame_script = {desc(&a, 0x5000, 0, 0xAA, 900), desc(&a, 0x6000, 0, 0xBB, 950), desc(&a, 0x6000, 1, 0xBC, 0),
                      desc(&a, 0x6001, 0, 0, 0)};
    fake::screen.ui_state = KILN_UI_STATE_PLAY;
    fake::screen.hud_screen = 22;  // a storage chest
    fake::target = 99;
    ui_frame(950);
    auto f = copy(o, 8);
    const auto* s = f.slots.data();
    CHECK(f.frame.ok == 1 && s[1].holder == 99 && (s[1].holder_flags & KUI_HOLDER_SERVER_PROVEN) &&
              s[1].server_entity == 950 && (s[1].view_flags & KUI_SERVER_ENTITY) && s[1].client_entity == 950 &&
              (s[0].holder_flags & KUI_HOLDER_SERVER_PROVEN) && s[0].server_entity == 900,
          "chest: the open chest's item entity is the server's (its holder is kiln.ui's target), the player's too");
    CHECK(s[2].server_entity == 0 && !(s[2].view_flags & KUI_SERVER_ENTITY) && (s[2].holder_flags & KUI_HOLDER_SERVER_PROVEN) &&
              s[3].server_entity == 0,
          "chest: a plain stack (no pide) and an empty slot have no server entity");
    fake::target = 123;  // kiln.ui names another container (a frame late): fail closed
    ui_frame(951);
    f = copy(o, 8);
    CHECK(f.slots[1].server_entity == 0 && !(f.slots[1].holder_flags & KUI_HOLDER_SERVER_PROVEN) &&
              f.slots[0].server_entity == 900,
          "chest: a holder that is not kiln.ui's target gets no server entity");
    fake::target = 99;
    fake::screen.hud_screen = 9;  // the backpack: no container screen, the target is not read
    ui_frame(952);
    f = copy(o, 8);
    CHECK(f.slots[1].server_entity == 0 && f.slots[0].server_entity == 900,
          "chest: off a chest, chest-style or factory screen no container is proven");
    for (uint8_t hud : {uint8_t{41}, uint8_t{28}}) {
        fake::screen.hud_screen = hud;
        ui_frame(953 + hud);
        CHECK(copy(o, 8).slots[1].server_entity == 950, "chest: the chest-style transfer and factory screens too");
    }
    fake::screen = KilnUiScreen{};
    fake::target = 0;
}

void slots_holders() {
    prime_slots();
    const KilnOwner o = fake::owner("mod:holders");
    uint32_t req = 0;
    KilnUiSlotsFrame fr{};
    fr.size = sizeof fr;
    T()->copy_slots(o, 0, 0, &fr, nullptr, 0, &req);
    arm_slots();
    FakeSlot a;
    g_frame_script = {desc(&a, 0x5000, 0, 0xAA, 900), desc(&a, 0x5001, 2, 0, 0), desc(&a, 0x6000, 0, 0xBB, 0),
                      desc(&a, 0x7000, 0, 0xCC, 0)};
    ui_frame(900);
    auto f1 = copy(o, 8);
    const auto* s = f1.slots.data();
    CHECK(s[0].holder == 77 && s[0].page_ordinal == 0 && s[1].holder == 77 && s[1].page_ordinal == 1 &&
              s[0].holder_flags ==
                  (KUI_HOLDER_KNOWN | KUI_HOLDER_ORDINAL | KUI_HOLDER_LOCAL_PLAYER | KUI_HOLDER_SERVER_PROVEN) &&
              s[2].holder == 99 && !(s[2].holder_flags & KUI_HOLDER_LOCAL_PLAYER) && s[3].holder_flags == 0 &&
              s[3].holder == 0 && s[0].holder_serial != 0 && s[0].holder_serial == s[1].holder_serial &&
              s[2].holder_serial != s[0].holder_serial,
          "holder: the page's model owner and ordinal, the local player flagged, an unknown page without holder");
    CHECK((s[0].holder_flags & KUI_HOLDER_LOCAL_PLAYER) && s[0].server_entity == 900 &&
              (s[0].view_flags & KUI_SERVER_ENTITY) && s[1].server_entity == 0 && !(s[1].view_flags & KUI_SERVER_ENTITY) &&
              !(s[2].holder_flags & KUI_HOLDER_SERVER_PROVEN) && s[3].server_entity == 0,
          "server entity (dev.30.5): the local player's item entity is the server's; an empty slot and a holder that is "
          "not the open container (no chest screen) have none");
    const uint64_t own = s[0].holder_serial, chest = s[2].holder_serial;
    ui_frame(901);
    auto f2 = copy(o, 8);
    CHECK(f2.slots[0].holder_serial == own && f2.slots[2].holder_serial == chest,
          "holder: the serials stay while the holders stay");
    g_slots_play.set_models({{77, {{0x5000, 0, 0xAA, 1, 900}, {0x5001, 0, 0, 0, 0}}}});  // the chest closed
    ui_frame(902);
    g_slots_play.set_models({{77, {{0x5000, 0, 0xAA, 1, 900}, {0x5001, 0, 0, 0, 0}}}, {99, {{0x6000, 0, 0xBB, 1, 0}}}});
    ui_frame(903);
    auto f3 = copy(o, 8);
    CHECK(f3.slots[0].holder_serial == own && f3.slots[2].holder == 99 && f3.slots[2].holder_serial != chest &&
              f3.slots[2].holder_serial > own,
          "holder: a holder back after a frame without it gets a new serial (never reused)");
    fake::client.session = 6;
    ui_frame(904);
    CHECK(copy(o, 8).slots[0].holder_serial != own, "holder: a new client session starts new serials");
}


// ============================================================================ S5b: slot clicks (kiln.ui.inventory)
const KilnUiInventoryApi* I() { return inventory_table(); }
struct ClicksSeen {
    std::vector<KilnUiSlotClick> got;
    bool throw_it = false;
};
void KILN_CALL on_click(const KilnUiSlotClick* c, void* user) {
    auto* s = static_cast<ClicksSeen*>(user);
    if (s->throw_it) throw std::runtime_error("click subscriber fault");
    s->got.push_back(*c);
}
KilnUiPointerPress press(float x, float y, uint32_t button = 1, uint32_t mods = 0) {
    KilnUiPointerPress p{};
    p.size = sizeof p;
    p.button = button;
    p.mods = mods;
    p.x = x;
    p.y = y;
    p.client_width = 2560;  // the fixture's picture (prime_slots: a 2560x1440 viewport)
    p.client_height = 1440;
    return p;
}
uint32_t do_press(const KilnUiPointerPress& p) { return fake::pointer_fn ? fake::pointer_fn(&p, fake::pointer_user) : 99; }
KilnUiSlotClickFilter click_filter(uint32_t button, uint32_t mods, uint32_t flags) {
    KilnUiSlotClickFilter f{};
    f.size = sizeof f;
    f.button = button;
    f.mods = mods;
    f.flags = flags;
    return f;
}
void prime_clicks() {
    prime_slots();
    set_installer(kListClicks, &kiln::uivalues::install_clicks);
    fake::rows.insert("ui.slots.click");
    fake::screen.ui_state = KILN_UI_STATE_PLAY;
    fake::screen.hud_screen = 22;  // a storage chest
}

void clicks_basics() {
    prime_clicks();
    const KilnOwner o = fake::owner("mod:clicks");
    ClicksSeen ctrl_take, plain, right;
    auto r = reg_record();
    auto f = click_filter(1, KILN_UI_MOD_CTRL, KUI_CLICK_TAKE);
    auto bad2 = click_filter(2, 0, 0), badm = click_filter(1, 8, 0), badf = click_filter(1, 0, 2);
    auto small = f;
    small.size = 8;
    CHECK(I()->subscribe_clicks(o, &bad2, &on_click, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT &&
              I()->subscribe_clicks(o, &badm, &on_click, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT &&
              I()->subscribe_clicks(o, &badf, &on_click, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT &&
              I()->subscribe_clicks(o, &small, &on_click, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT &&
              I()->subscribe_clicks(0, &f, &on_click, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT &&
              I()->subscribe_clicks(o, &f, nullptr, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT,
          "clicks: the middle button, unknown modifiers or flags, a short filter, owner 0, no fn -> INVALID_ARGUMENT");
    fake::rows.erase("ui.slots.click");
    CHECK(I()->subscribe_clicks(o, &f, &on_click, &ctrl_take, &r) == KILN_ERR_UNAVAILABLE && !fake::pointer_fn,
          "clicks: ui.slots.click off -> UNAVAILABLE, no press subscription");
    fake::rows.insert("ui.slots.click");
    CHECK(I()->subscribe_clicks(o, &f, &on_click, &ctrl_take, &r) == KILN_OK && r.ok == 1 && fake::pointer_fn &&
              arm_slots(),
          "clicks: subscribed; the slot sites and kiln.ui's press subscription went in");
    auto fp = click_filter(1, 0, 0), fr = click_filter(3, KILN_UI_MOD_CTRL, KUI_CLICK_TAKE);
    auto r2 = reg_record(), r3 = reg_record();
    CHECK(I()->subscribe_clicks(o, &fp, &on_click, &plain, &r2) == KILN_OK && r2.ok == 1 &&
              I()->subscribe_clicks(o, &fr, &on_click, &right, &r3) == KILN_OK && r3.ok == 1,
          "clicks: two more filters (plain left; Ctrl+right)");

    CHECK(do_press(press(50, 50, 1, KILN_UI_MOD_CTRL)) == KILN_UI_POINTER_PASS,
          "press: no slot frame yet -> PASS (the game gets it)");
    FakeSlot a;  // outer {10, 20, 80, 80} units; ppu 1.3333, client = the 2560x1440 picture: pixels 13.3..120, 26.7..133
    g_frame_script = {desc(&a, 0x5000, 2, 0xAA, 900)};
    ui_frame(1000);
    CHECK(do_press(press(50, 50, 1, KILN_UI_MOD_CTRL)) == KILN_UI_POINTER_TAKE && ctrl_take.got.empty(),
          "press: Ctrl+left on the slot -> TAKE (a subscriber asked), delivered only after the next frame");
    ui_frame(1001);
    CHECK(ctrl_take.got.size() == 1 && plain.got.empty() && right.got.empty() && ctrl_take.got[0].taken == 1 &&
              ctrl_take.got[0].slot.client_entity == 900 && ctrl_take.got[0].slot.item == 0xAA &&
              ctrl_take.got[0].slot.inventory_page == 0x5000 && ctrl_take.got[0].slot.slot_index == 2 &&
              ctrl_take.got[0].mods == KILN_UI_MOD_CTRL && ctrl_take.got[0].frame == 1000 &&
              ctrl_take.got[0].screen.hud_screen == 22 && ctrl_take.got[0].size == sizeof(KilnUiSlotClick),
          "deliver: only the matching filter, with the slot's identity (page, index, item, pide) and the frame");
    ui_frame(1002);
    CHECK(ctrl_take.got.size() == 1, "deliver: once");
    CHECK(do_press(press(50, 50)) == KILN_UI_POINTER_PASS, "press: a plain left click (observe only) -> PASS");
    ui_frame(1003);
    CHECK(plain.got.size() == 1 && plain.got[0].taken == 0 && ctrl_take.got.size() == 1,
          "deliver: the observer gets it, taken 0; the exact modifiers keep Ctrl's filter out");
    CHECK(do_press(press(50, 50, 1, KILN_UI_MOD_CTRL | KILN_UI_MOD_SHIFT)) == KILN_UI_POINTER_PASS,
          "press: Ctrl+Shift matches no filter (modifiers are exact) -> PASS");
    CHECK(do_press(press(500, 500, 1, KILN_UI_MOD_CTRL)) == KILN_UI_POINTER_PASS, "press: off every slot -> PASS");
    CHECK(do_press(press(50, 50, 3, KILN_UI_MOD_CTRL)) == KILN_UI_POINTER_TAKE, "press: Ctrl+right -> its own filter");
    ui_frame(1004);
    CHECK(right.got.size() == 1 && right.got[0].button == 3 && ctrl_take.got.size() == 1, "deliver: the right button");

    // fail closed
    fake::screen.hud_screen = 1;  // the play view: the hotbar is drawn, a click attacks
    ui_frame(1005);
    CHECK(do_press(press(50, 50, 1, KILN_UI_MOD_CTRL)) == KILN_UI_POINTER_PASS, "closed: the play view (HUD 1) -> PASS");
    fake::screen.hud_screen = 9;
    ui_frame(1006);
    CHECK(do_press(press(50, 50, 1, KILN_UI_MOD_CTRL)) == KILN_UI_POINTER_TAKE, "open: the backpack (HUD 9)");
    ui_frame(1007);
    fake::ticks += 251;
    CHECK(do_press(press(50, 50, 1, KILN_UI_MOD_CTRL)) == KILN_UI_POINTER_PASS, "closed: a frame older than 250 ms -> PASS");
    ui_frame(1008);
    fake::client.session = 9;
    CHECK(do_press(press(50, 50, 1, KILN_UI_MOD_CTRL)) == KILN_UI_POINTER_PASS, "closed: another client session -> PASS");
    fake::client.session = 5;
    put(g_system, 0x48, 0.0f);  // no usable viewport
    ui_frame(1009);
    CHECK(do_press(press(50, 50, 1, KILN_UI_MOD_CTRL)) == KILN_UI_POINTER_PASS, "closed: no usable viewport -> PASS");
    put(g_system, 0x48, 1.3333f);
    ui_frame(1010);
    const size_t before = ctrl_take.got.size();
    CHECK(T()->unsubscribe(r.handle) == KILN_OK && do_press(press(50, 50, 1, KILN_UI_MOD_CTRL)) == KILN_UI_POINTER_PASS,
          "unsubscribe: the filter is gone -> PASS");
    ui_frame(1011);
    CHECK(ctrl_take.got.size() == before, "unsubscribe: nothing delivered");

    // a subscriber that faults five times is removed
    plain.throw_it = true;
    for (int i = 0; i < 5; ++i) {
        do_press(press(50, 50));
        ui_frame(1100 + i);
    }
    CHECK(do_press(press(50, 50)) == KILN_UI_POINTER_PASS && providers(kListClicks)->size() == 1,
          "faults: five in a row remove the subscriber (the Ctrl+right one stays)");
}

void clicks_mapping_and_slot_at() {
    prime_clicks();
    const KilnOwner o = fake::owner("mod:map");
    KilnUiSlotMapping m{};
    m.size = sizeof m;
    CHECK(I()->mapping(o, 1920, 1080, &m) == KILN_OK && m.ok == 0 && m.reason == KUI_NO_FRAME,
          "mapping: no frame yet -> KUI_NO_FRAME (and the slot sites went in)");
    arm_slots();
    FakeSlot a, b;
    b.outer[0] = 100;  // pixels 146.7..253.3
    g_frame_script = {desc(&a, 0x5000, 0, 0xAA, 900), desc(&b, 0x5000, 1, 0xBB, 901)};
    ui_frame(2000);
    CHECK(I()->mapping(o, 2560, 1440, &m) == KILN_OK && m.ok == 1 && m.scale_x == 1.3333f && m.offset_x == 0 &&
              !(m.flags & KUI_MAP_SCALED) && !(m.flags & KUI_MAP_VERIFIED) && m.frame == 2000,
          "mapping: a client of the picture's (viewport's) size -> pixels = units * ppu; never VERIFIED in v1");
    CHECK(I()->mapping(o, 0, 0, &m) == KILN_OK && m.ok == 1 && m.scale_x == 1.3333f && !(m.flags & KUI_MAP_SCALED),
          "mapping: target 0 -> the picture's own pixels, not SCALED");
    CHECK(I()->mapping(o, 5120, 2880, &m) == KILN_OK && m.ok == 1 && std::fabs(m.scale_x - 2.6666f) < 1e-3f &&
              (m.flags & KUI_MAP_SCALED),
          "mapping: a target twice the picture -> scaled twice, flagged SCALED");
    CHECK(I()->mapping(o, 1920, 1080, &m) == KILN_OK && m.ok == 1 && std::fabs(m.scale_x - 1.0f) < 1e-3f &&
              (m.flags & KUI_MAP_SCALED),
          "mapping: a 1920x1080 target of the canvas's size in units is still scaled from the picture (issue 107)");
    KilnUiSlotHit h{};
    h.size = sizeof h;
    CHECK(I()->slot_at(o, 200, 50, 2560, 1440, &h) == KILN_OK && h.ok == 1 && h.slot.item == 0xBB &&
              h.slot.slot_index == 1 && h.pointer_screen == 1,
          "slot_at: the slot under a point, and whether the screen takes clicks");
    CHECK(I()->slot_at(o, 400, 50, 2560, 1440, &h) == KILN_OK && h.ok == 0 && h.reason == KUI_NO_SLOT,
          "slot_at: between slots -> KUI_NO_SLOT");
    {  // a caller built against the 112-byte slot record (before dev.30.5): accepted, nothing written past its size
        constexpr uint32_t old_size = offsetof(KilnUiSlotHit, slot) + offsetof(KilnUiVisibleSlotV2, level);
        alignas(KilnUiSlotHit) uint8_t buf[sizeof(KilnUiSlotHit)];
        std::memset(buf, 0xCD, sizeof buf);
        auto* old = reinterpret_cast<KilnUiSlotHit*>(buf);
        old->size = old_size;
        CHECK(I()->slot_at(o, 200, 50, 2560, 1440, old) == KILN_OK && old->ok == 1 && old->slot.item == 0xBB &&
                  buf[old_size] == 0xCD && buf[sizeof buf - 1] == 0xCD,
              "slot_at (dev.30.5): an old 112-byte slot record is accepted and nothing is written past it");
        old->size = old_size - 4;
        CHECK(I()->slot_at(o, 200, 50, 2560, 1440, old) == KILN_ERR_INVALID_ARGUMENT, "slot_at: shorter -> INVALID_ARGUMENT");
    }
    fake::cursor[0] = 60;
    fake::cursor[2] = 2560;
    fake::cursor[3] = 1440;
    CHECK(I()->slot_at(o, -1, -1, 0, 0, &h) == KILN_OK && h.ok == 1 && h.slot.item == 0xAA,
          "slot_at: x < 0 -> the cursor in the game window");
    fake::cursor[2] = 1920;
    fake::cursor[3] = 1080;
    fake::cursor_ok = false;
    CHECK(I()->slot_at(o, -1, -1, 0, 0, &h) == KILN_OK && h.ok == 0 && h.reason == KUI_NO_SLOT,
          "slot_at: no game window in front -> KUI_NO_SLOT");
    fake::client_side = false;
    CHECK(I()->slot_at(o, 1, 1, 0, 0, &h) == KILN_ERR_UNAVAILABLE && I()->mapping(o, 0, 0, &m) == KILN_ERR_UNAVAILABLE,
          "server: UNAVAILABLE");
}

// a click pressed in one client session and not yet delivered when the world is left reaches nobody: its slot's item
// entity names an item of the old world
void clicks_across_a_session_change() {
    prime_clicks();
    const KilnOwner o = fake::owner("mod:session");
    ClicksSeen seen;
    auto r = reg_record();
    auto f = click_filter(1, 0, KUI_CLICK_TAKE);
    fake::client.session = 5;
    CHECK(I()->subscribe_clicks(o, &f, &on_click, &seen, &r) == KILN_OK && r.ok == 1 && arm_slots(),
          "session: subscribed");
    FakeSlot a;
    g_frame_script = {desc(&a, 0x5000, 2, 0xAA, 900)};
    ui_frame(3000);
    CHECK(do_press(press(50, 50)) == KILN_UI_POINTER_TAKE, "session: a press on the slot in session 5");
    fake::client.session = 6;  // the world was left and another joined before the next frame
    ui_frame(3001);
    CHECK(seen.got.empty(), "session: the next frame is of another session -> the old click is dropped, not delivered");
    ui_frame(3002);
    CHECK(do_press(press(50, 50)) == KILN_UI_POINTER_TAKE, "session: a press in the new session");
    ui_frame(3003);
    CHECK(seen.got.size() == 1 && seen.got[0].session == 6, "session: delivered in its own session");
    fake::client.session = 5;
}

void clicks_without_kiln_ui() {
    prime_clicks();
    fake::pointer_ok = false;  // an older kiln-ui.dll: no subscribe_pointer_press
    const KilnOwner o = fake::owner("mod:old");
    auto f = click_filter(1, 0, 0);
    auto r = reg_record();
    CHECK(I()->subscribe_clicks(o, &f, &on_click, nullptr, &r) == KILN_ERR_UNAVAILABLE &&
              std::find(fake::rows_off.begin(), fake::rows_off.end(), "ui.slots.click") != fake::rows_off.end(),
          "clicks: kiln.ui without presses -> UNAVAILABLE, ui.slots.click reported off");
}

// ============================================================ S5c: the backpack/chest screen view (kiln.ui.inventory v2)
KilnUiScreenView view_record() {
    KilnUiScreenView v{};
    v.size = sizeof v;
    return v;
}
bool near(float a, float b) { return std::fabs(a - b) < 0.05f; }

void screen_view_chest_and_backpack() {
    prime_slots();
    fake::screen.ui_state = KILN_UI_STATE_PLAY;
    fake::screen.hud_screen = 22;  // a storage chest
    fake::target = 99;             // kiln.ui's play.target: the chest (holder 99 of page 0x6000)
    const KilnOwner o = fake::owner("mod:panels");
    CHECK(I()->header.size == sizeof(KilnUiInventoryApi) && I()->header.version == 2 &&
              offsetof(KilnUiInventoryApi, screen_view) == 40 && sizeof(KilnUiInventoryApi) == 48,
          "v2: screen_view appended at 40 after unsubscribe, the table is 48 bytes, version 2");
    auto v = view_record();
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_ERR_UNAVAILABLE, "view: ui.inventory.panels off -> UNAVAILABLE");
    fake::rows.insert("ui.inventory.panels");
    auto small = view_record();
    small.size = 8;
    CHECK(I()->screen_view(0, 1920, 1080, &v) == KILN_ERR_INVALID_ARGUMENT &&
              I()->screen_view(o, 1920, 1080, nullptr) == KILN_ERR_INVALID_ARGUMENT &&
              I()->screen_view(o, 1920, 1080, &small) == KILN_ERR_INVALID_ARGUMENT,
          "view: owner 0, no record, a short record -> INVALID_ARGUMENT");
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_OK && v.ok == 0 && v.reason == KUI_NO_FRAME && v.kind == 0,
          "view: no frame yet -> KUI_NO_FRAME (the slot sites went in)");
    arm_slots();
    FakeSlot mine, chest;           // outer {10, 20, 80, 80} units; ppu 1.3333 on a 2560x1440 picture
    chest.outer[0] = 200;           // the chest's slot further right: pixels 266.7..373.3
    g_frame_script = {desc(&mine, 0x5000, 0, 0xAA, 900), desc(&chest, 0x6000, 0, 0xBB, 0)};
    ui_frame(4000);
    v = view_record();
    CHECK(I()->screen_view(o, 2560, 1440, &v) == KILN_OK && v.ok == 1 && v.kind == KUI_VIEW_CHEST && v.hud_screen == 22 &&
              v.container == 99 && v.local_player == 77 && v.frame == 4000 && v.session == 5 && v.slot_count == 2 &&
              v.player_slots == 1 && v.container_slots == 1 && (v.flags & KUI_VIEW_HOLDER_MATCH) &&
              !(v.flags & KUI_VIEW_SCALED) && v.size == sizeof v,
          "chest: kind, the chest's entity (play.target), seen again as the holder of its slots");
    CHECK(near(v.all_px.x, 13.33f) && near(v.all_px.y, 26.67f) && near(v.all_px.width, 360.0f) &&
              near(v.all_px.height, 106.66f) && near(v.player_px.x, 13.33f) && near(v.player_px.width, 106.66f) &&
              near(v.container_px.x, 266.66f) && near(v.container_px.width, 106.66f),
          "chest: the rectangles of all slots, the player's and the chest's, in pixels");
    v = view_record();
    CHECK(I()->screen_view(o, 5120, 2880, &v) == KILN_OK && v.ok == 1 && (v.flags & KUI_VIEW_SCALED) &&
              near(v.all_px.x, 26.66f) && near(v.container_px.width, 213.33f),
          "chest: a target twice the picture -> rectangles twice as large, SCALED");
    fake::target = 123;  // play.target names another entity than the drawn slots' holder (a frame late)
    v = view_record();
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_OK && v.ok == 1 && v.container == 123 && v.container_slots == 0 &&
              !(v.flags & KUI_VIEW_HOLDER_MATCH) && v.container_px.width == 0,
          "chest: a target no drawn slot belongs to -> no HOLDER_MATCH, an empty container rectangle");
    fake::target = 99;
    fake::screen.hud_screen = 9;  // kiln.ui moved on (the backpack) while the latest slot frame is still the chest's
    v = view_record();
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_OK && v.ok == 1 && v.kind == KUI_VIEW_CHEST && v.container == 0,
          "chest: kiln.ui shows another screen than the frame -> its target is not taken (0)");

    ui_frame(4001);  // the backpack (HUD 9) drawn
    v = view_record();
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_OK && v.ok == 1 && v.kind == KUI_VIEW_BACKPACK && v.hud_screen == 9 &&
              v.container == 0 && v.player_slots == 1,
          "backpack: HUD 9, no container");
    fake::screen.hud_screen = 4;  // the in-game menu
    fake::screen.crafting = 1;    // its crafting tab: Ui.Crafting's panels
    ui_frame(4002);
    v = view_record();
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_OK && v.ok == 0 && v.reason == KUI_NO_PANEL_SCREEN,
          "in-game menu, crafting tab -> KUI_NO_PANEL_SCREEN");
    fake::screen.crafting = 0;
    ui_frame(4003);
    v = view_record();
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_OK && v.ok == 1 && v.kind == KUI_VIEW_BACKPACK && v.hud_screen == 4,
          "in-game menu with the player's slots drawn -> the backpack");
    g_frame_script = {desc(&chest, 0x6000, 0, 0xBB, 0)};  // another tab draws slots, none of them the player's
    ui_frame(4004);
    v = view_record();
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_OK && v.ok == 0 && v.reason == KUI_NO_SLOT && v.kind == KUI_VIEW_BACKPACK,
          "in-game menu without the player's slots (map, character) -> KUI_NO_SLOT");
    g_frame_script = {};
    fake::screen.hud_screen = 9;
    ui_frame(4005);
    v = view_record();
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_OK && v.ok == 0 && v.reason == KUI_NO_SLOT,
          "backpack with no slot drawn yet -> KUI_NO_SLOT");

    // fail closed
    g_frame_script = {desc(&mine, 0x5000, 0, 0xAA, 900)};
    for (uint8_t hud : {1, 25, 27, 28, 21, 45}) {
        fake::screen.hud_screen = hud;
        ui_frame(4100 + hud);
        v = view_record();
        CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_OK && v.ok == 0 && v.reason == KUI_NO_PANEL_SCREEN && v.kind == 0,
              "closed: the play view, stations, factories, loot chests, the Gem Forge -> KUI_NO_PANEL_SCREEN");
    }
    fake::screen.hud_screen = 22;
    ui_frame(4200);
    fake::ticks += 251;
    v = view_record();
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_OK && v.ok == 0 && v.reason == KUI_STALE_FRAME,
          "closed: a frame older than 250 ms -> KUI_STALE_FRAME");
    put(g_system, 0x48, 0.0f);
    ui_frame(4201);
    v = view_record();
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_OK && v.ok == 0 && v.reason == KUI_NO_VIEWPORT &&
              v.kind == KUI_VIEW_CHEST && v.container == 99 && v.all_px.width == 0,
          "closed: no usable viewport -> KUI_NO_VIEWPORT, the kind and the container still said");
    put(g_system, 0x48, 1.3333f);
    fake::revoke(o);
    CHECK(I()->screen_view(o, 1920, 1080, &v) == KILN_ERR_REVOKED, "view: a retired owner -> REVOKED");
    fake::client_side = false;
    const KilnOwner o2 = fake::owner("mod:server");
    CHECK(I()->screen_view(o2, 1920, 1080, &v) == KILN_ERR_UNAVAILABLE, "view: a server -> UNAVAILABLE");
}


// GitHub issue 107: the mapping at real resolutions, UI scales and boxed viewports. The UI system as the game computes it
// (client 26430625, 0xa4fb40): canvas = 1920x1080 units times the UI scale, grown along the longer side; pixels per unit
// = min(w / 1920s, h / 1080s), so canvas * ppu is the viewport's size; the viewport is the picture's pixels
void set_game_canvas(float vx, float vy, float w, float h, float scale) {
    const float a = (w / h) / (1920.0f / 1080.0f);
    put(g_system, 0x30, 1920.0f * scale * std::max(a, 1.0f));
    put(g_system, 0x34, 1080.0f * scale * std::max(1.0f / a, 1.0f));
    put(g_system, 0x38, vx);
    put(g_system, 0x3c, vy);
    put(g_system, 0x40, w);
    put(g_system, 0x44, h);
    put(g_system, 0x48, std::min(w / (1920.0f * scale), h / (1080.0f * scale)));
}

void mapping_across_resolutions() {
    prime_clicks();
    fake::rows.insert("ui.inventory.panels");
    const KilnOwner o = fake::owner("mod:resolutions");
    ClicksSeen seen;
    auto r = reg_record();
    auto filter = click_filter(1, 0, 0);
    CHECK(I()->subscribe_clicks(o, &filter, &on_click, &seen, &r) == KILN_OK && r.ok == 1 && arm_slots(),
          "resolutions: a click subscriber, the slot sites armed");
    FakeSlot first, second;  // outer {10, 20, 80, 80} and {100, 20, 80, 80} units: two backpack slots side by side
    second.outer[0] = 100;
    g_frame_script = {desc(&first, 0x5000, 0, 0xAA, 900), desc(&second, 0x5000, 1, 0xBB, 901)};
    struct Case {
        const char* name;
        float vx, vy, w, h, scale;  // the game's viewport (pixels) and UI scale
        float tw, th;               // the target (0: the picture's own pixels)
        float ppu, canvas_w;        // what the game computes (checked: the fixture is the game's formula)
    };
    const Case cases[] = {
        {"1920x1080", 0, 0, 1920, 1080, 1, 1920, 1080, 1, 1920},
        {"2560x1440", 0, 0, 2560, 1440, 1, 2560, 1440, 1.3333f, 1920},
        {"3840x2160 (the report)", 0, 0, 3840, 2160, 1, 3840, 2160, 2, 1920},
        {"3440x1440 ultrawide", 0, 0, 3440, 1440, 1, 3440, 1440, 1.3333f, 2580},
        {"3840x2160 at UI scale 1.25", 0, 0, 3840, 2160, 1.25f, 3840, 2160, 1.6f, 2400},
        {"2560x1440 at UI scale 0.8", 0, 0, 2560, 1440, 0.8f, 2560, 1440, 1.6667f, 1536},
        {"1920x1080 at UI scale 1.25 (below 1 px per unit)", 0, 0, 1920, 1080, 1.25f, 1920, 1080, 0.8f, 2400},
        {"1280x720", 0, 0, 1280, 720, 1, 1280, 720, 0.6667f, 1920},
        {"a 4:3 viewport pillarboxed in 1920x1080", 240, 0, 1440, 1080, 1, 1920, 1080, 0.75f, 1920},
        {"a 21:9 viewport letterboxed in 1920x1080", 0, 135, 1920, 810, 1, 1920, 1080, 0.75f, 2560},
        {"pillarboxed, on an overlay twice the picture", 240, 0, 1440, 1080, 1, 3840, 2160, 0.75f, 1920},
        {"3840x2160 drawn into a 1920x1080 client area", 0, 0, 3840, 2160, 1, 1920, 1080, 2, 1920},
        {"3840x2160, target 0 (the picture's pixels)", 0, 0, 3840, 2160, 1, 0, 0, 2, 1920},
    };
    uint64_t frame = 5000;
    for (const Case& c : cases) {
        set_game_canvas(c.vx, c.vy, c.w, c.h, c.scale);
        ui_frame(++frame);
        const float pw = c.w + 2 * c.vx, ph = c.h + 2 * c.vy;
        const float kx = c.tw > 0 ? c.tw / pw : 1, ky = c.th > 0 ? c.th / ph : 1;
        const float sx = c.ppu * kx, sy = c.ppu * ky, ox = c.vx * kx, oy = c.vy * ky;
        const bool scaled = c.tw > 0 && (c.tw != pw || c.th != ph);
        std::string what = std::string("resolutions, ") + c.name + ": ";
        float canvas_w = 0, ppu = 0;
        std::memcpy(&canvas_w, g_system + 0x30, 4);
        std::memcpy(&ppu, g_system + 0x48, 4);
        CHECK(near(canvas_w, c.canvas_w) && std::fabs(ppu - c.ppu) < 1e-3f &&
                  std::fabs(canvas_w * ppu - c.w) < 0.5f,
              "%s%s", what.c_str(), "the game's canvas (units) times ppu is the viewport (pixels)");
        KilnUiSlotMapping m{};
        m.size = sizeof m;
        CHECK(I()->mapping(o, c.tw, c.th, &m) == KILN_OK && m.ok == 1 && std::fabs(m.scale_x - sx) < 1e-3f &&
                  std::fabs(m.scale_y - sy) < 1e-3f && near(m.offset_x, ox) && near(m.offset_y, oy) &&
                  ((m.flags & KUI_MAP_SCALED) != 0) == scaled,
              "%s%s", what.c_str(), "mapping: ppu times target / picture, the viewport's offset, SCALED only for another size");
        // the second slot's centre, units (140, 60), in the target's pixels; and where the canvas-based mapping put it
        const float px = ox + 140 * sx, py = oy + 60 * sy;
        KilnUiSlotHit h{};
        h.size = sizeof h;
        CHECK(I()->slot_at(o, px, py, c.tw, c.th, &h) == KILN_OK && h.ok == 1 && h.slot.slot_index == 1 &&
                  h.slot.item == 0xBB,
              "%s%s", what.c_str(), "slot_at: the slot under its own centre");
        CHECK(I()->slot_at(o, ox + 50 * sx, oy + 60 * sy, c.tw, c.th, &h) == KILN_OK && h.ok == 1 &&
                  h.slot.slot_index == 0 &&
                  I()->slot_at(o, ox + 95 * sx, py, c.tw, c.th, &h) == KILN_OK && h.ok == 0 && h.reason == KUI_NO_SLOT,
              "%s%s", what.c_str(), "slot_at: the first slot left of it, nothing in the gap between");
        auto v = view_record();
        CHECK(I()->screen_view(o, c.tw, c.th, &v) == KILN_OK && v.ok == 1 && v.player_slots == 2 &&
                  near(v.player_px.x, ox + 10 * sx) && near(v.player_px.y, oy + 20 * sy) &&
                  near(v.player_px.width, 170 * sx) && near(v.player_px.height, 80 * sy) &&
                  ((v.flags & KUI_VIEW_SCALED) != 0) == scaled,
              "%s%s", what.c_str(), "screen_view: the slots' rectangle in the target's pixels");
        if (c.tw > 0) {  // a press carries its client area's size
            seen.got.clear();
            KilnUiPointerPress p = press(px, py);
            p.client_width = c.tw;
            p.client_height = c.th;
            do_press(p);
            ui_frame(++frame);
            CHECK(seen.got.size() == 1 && seen.got[0].slot.slot_index == 1 && seen.got[0].slot.item == 0xBB,
                  "%s%s", what.c_str(), "a press on the second slot reaches its subscriber with that slot");
        }
    }
    // the report's own numbers: 4K, 2 px per unit. The second slot spans 200..360 x 40..200 pixels; the canvas-based
    // mapping drew it at 400..720 x 80..400 (twice), and a press at its real place found nothing
    set_game_canvas(0, 0, 3840, 2160, 1);
    ui_frame(++frame);
    KilnUiSlotHit h{};
    h.size = sizeof h;
    CHECK(I()->slot_at(o, 280, 120, 3840, 2160, &h) == KILN_OK && h.ok == 1 && h.slot.slot_index == 1 &&
              I()->slot_at(o, 560, 240, 3840, 2160, &h) == KILN_OK && h.ok == 0,
          "issue 107: at 3840x2160 the slot is at unit * 2 px, not at twice that");
    // a viewport the frame cannot place (a box offset that leaves no picture) -> no mapping
    put(g_system, 0x38, -2000.0f);
    ui_frame(++frame);
    KilnUiSlotMapping m{};
    m.size = sizeof m;
    CHECK(I()->mapping(o, 1920, 1080, &m) == KILN_OK && m.ok == 0 && m.reason == KUI_NO_VIEWPORT,
          "resolutions: a viewport offset leaving no picture -> KUI_NO_VIEWPORT");
}

// ========================================================================== S6: tooltip lines and the details window
using DetailHookFn = void (*)(void*, uint8_t);
DetailHookFn g_detail_hook = nullptr;
int g_lines_points = 1;              // how often the game reaches the merge point in one detail view
uint8_t* g_nested_record = nullptr;  // a detail view drawn inside the current one
void game_item_detail(void*, uint8_t) {
    if (g_nested_record) {
        uint8_t* inner = g_nested_record;
        g_nested_record = nullptr;
        g_detail_hook(inner, 0);
    }
    for (int i = 0; i < g_lines_points; ++i) {
        KilnRegisters r{};
        if (KilnMidFn fn = mid_at("ui.values/DetailLinesAppend")) fn(&r, nullptr);
    }
}
std::vector<std::string> g_symbol_asks;

struct LinesScript {
    std::vector<std::string> lines;
    KilnResult result = KILN_OK;
    KilnUiTextId foreign = 0;  // appended after the lines
    bool edit_count = false;   // writes writer->count itself
    int calls = 0;
    std::vector<KilnResult> appends;
    KilnUiItemView view{};
};
KilnResult KILN_CALL lines_provider(const KilnUiProviderContext* c, const KilnUiItemView* v, KilnUiLineWriter* w,
                                    void* user) {
    auto* s = static_cast<LinesScript*>(user);
    ++s->calls;
    s->view = *v;
    s->appends.clear();
    for (const auto& l : s->lines) {
        KilnUiTextId id = 0;
        c->text->intern(c, KilnStr{l.data(), l.size()}, &id);
        s->appends.push_back(w->append(w, id));
    }
    if (s->foreign) s->appends.push_back(w->append(w, s->foreign));
    if (s->edit_count) w->count = 16;
    return s->result;
}
std::vector<std::string> lines_of(const KilnUiTooltipDetails& d) {
    std::vector<std::string> out;
    for (uint32_t i = 0; i < d.count; ++i) out.emplace_back(d.lines[i].ptr, d.lines[i].len);
    return out;
}
std::vector<std::string> numbered(const char* prefix, int n) {
    std::vector<std::string> v;
    for (int i = 1; i <= n; ++i) v.push_back(std::string(prefix) + std::to_string(i));
    return v;
}

void prime_lines() {
    prime_bars();
    set_installer(kListLines, &kiln::uivalues::install_lines);
    fake::symbols["ui/ItemDetail"] = 0x140c109f0ull;
    fake::symbols["ui/DetailLinesAppend"] = 0x140c1216eull;
    fake::client = ClientNow{77, 7, 300};
    fake::screen.frame = 1200;
    g_lines_points = 1;
    g_nested_record = nullptr;
    g_symbol_asks.clear();
    Env& e = env();
    static bool (*plain)(const char*, uintptr_t*) = nullptr;
    if (!plain) plain = e.symbol;
    e.symbol = [](const char* n, uintptr_t* out) {
        g_symbol_asks.emplace_back(n);
        return plain(n, out);
    };
}
bool arm_lines() {
    for (const auto& r : fake::raws)
        if (r.label == "ui.values/ItemDetail") {
            g_detail_hook = reinterpret_cast<DetailHookFn>(r.fn);
            *r.original = reinterpret_cast<void*>(&game_item_detail);
            return true;
        }
    return false;
}
KilnHandle add_lines(KilnOwner o, uint32_t item, LinesScript* s) {
    auto r = reg_record();
    return T()->tooltip_lines(o, item, &lines_provider, s, &r) == KILN_OK && r.ok ? r.handle : 0;
}
KilnUiTooltipDetails read_details(KilnOwner o, uint32_t which) {
    KilnUiTooltipDetails d{};
    d.size = sizeof d;
    T()->tooltip_details(o, which, &d);
    return d;
}

void lines_collect() {
    prime_lines();
    const KilnOwner a = fake::owner("mod:lines-a"), b = fake::owner("mod:lines-b"), c = fake::owner("mod:lines-c");
    LinesScript s1, s2, s3, s4;
    s1.lines = numbered("A", 10);
    s2.lines = numbered("B", 2);
    s2.result = KILN_ERR_UNAVAILABLE;  // refuses after staging two
    s3.lines = numbered("C", 7);       // 10 + 7 = 17: the 17th entry is refused, and with it C's lines
    s4.lines = {"", "D1"};             // an empty line keeps its place
    add_lines(a, 0, &s1);
    add_lines(b, 0, &s2);
    add_lines(c, 0, &s3);
    add_lines(c, 0, &s4);
    CHECK(fake::mids.size() == 1 && fake::raws.size() == 1 && arm_lines(),
          "install: the merge-point mid and the ItemDetail link, once");
    fill_view_bytes(g_mem.record, 0x5000, 2, 0xAA, 1, 900, 0, 0);
    g_lines_points = 2;  // the merge point twice in one view: collected once
    g_detail_hook(g_mem.record, 0);
    auto d = read_details(a, 1);
    auto expect = numbered("A", 10);
    expect.push_back("");
    expect.push_back("D1");
    CHECK(d.ok == 1 && lines_of(d) == expect && s1.calls == 1,
          "lines: a refused provider and one over the 16 entries lose only their own lines; collected once per "
          "occurrence (%u lines)",
          d.count);
    CHECK(s3.appends.size() == 7 && s3.appends[5] == KILN_OK && s3.appends[6] == KILN_ERR_BUFFER_TOO_SMALL,
          "lines: the 17th entry of the occurrence is refused (TEXT_BUDGET)");
    CHECK(d.item == 0xAA && d.inventory_page == 0x5000 && d.client_entity == 900 && d.session == 7 &&
              d.source_frame == 1201 && d.view_flags == (KUI_DETAIL_COPY | KUI_INVENTORY_SLOT | KUI_CLIENT_ENTITY) &&
              s1.view.item == 0xAA,
          "lines: the snapshot names the item, its slot and the frame; providers see the detail copy");
    bool native = false;
    for (const auto& n : g_symbol_asks) native |= n == "ui/NativeTextLine" || n == "ui/NativeTextDraw";
    CHECK(!native && fake::mids.size() == 1, "lines: no native text line or draw is resolved or called");
    // a foreign token and a writer edited directly are invalid (a fault), not a refusal
    prime_lines();
    const KilnOwner f = fake::owner("mod:foreign");
    KilnUiTextId theirs = 0;
    text::intern("mod:other", "not mine", &theirs);
    LinesScript bad1, bad2, good;
    bad1.lines = {"x"};
    bad1.foreign = theirs;
    bad2.lines = {"y"};
    bad2.edit_count = true;
    good.lines = {"z"};
    add_lines(f, 0, &bad1);
    add_lines(f, 0, &bad2);
    add_lines(f, 0, &good);
    arm_lines();
    fill_view_bytes(g_mem.record, 0x5000, 2, 0xAA, 1, 900, 0, 0);
    g_detail_hook(g_mem.record, 0);
    CHECK(lines_of(read_details(f, 1)) == (std::vector<std::string>{"z"}) && faults_of(kListLines) == 1 &&
              fake::logged("wrote an invalid line") == 2,
          "lines: a foreign token or a direct edit of the writer drops that provider's lines as a fault");
    // nested detail views: each collects over its own copy
    prime_lines();
    const KilnOwner n = fake::owner("mod:nested");
    LinesScript ns;
    ns.lines = {"n"};
    add_lines(n, 0, &ns);
    arm_lines();
    static uint8_t inner[0x180];
    fill_view_bytes(inner, 0x5000, 5, 0xAB, 1, 901, 0, 0);
    fill_view_bytes(g_mem.record, 0x5000, 2, 0xAA, 1, 900, 0, 0);
    g_nested_record = inner;
    g_detail_hook(g_mem.record, 0);
    CHECK(ns.calls == 2 && read_details(n, 1).item == 0xAA,
          "nesting: the inner view collects over its own copy, the outer one over its own after it");
}

void lines_window() {
    prime_lines();
    const KilnOwner o = fake::owner("mod:window");
    KilnUiTooltipOpen op{};
    op.size = sizeof op;
    LinesScript s;
    s.lines = {"first"};
    add_lines(o, 0, &s);
    arm_lines();
    CHECK(T()->open_tooltip_details(o, &op) == KILN_OK && op.ok == 0 && op.reason == KUI_NO_TOOLTIP,
          "window: nothing inspected yet -> KUI_NO_TOOLTIP");
    fill_view_bytes(g_mem.record, 0x5000, 2, 0xAA, 1, 900, 0, 0);
    g_detail_hook(g_mem.record, 0);
    CHECK(T()->open_tooltip_details(o, &op) == KILN_OK && op.ok == 1 && op.session == 7 && op.source_frame == 1201 &&
              read_details(o, 0).open == 1 && lines_of(read_details(o, 0)) == (std::vector<std::string>{"first"}),
          "window: open freezes the last snapshot");
    s.lines = {"second"};
    fake::screen.frame = 1300;
    g_detail_hook(g_mem.record, 0);
    CHECK(lines_of(read_details(o, 0)) == (std::vector<std::string>{"first"}) &&
              lines_of(read_details(o, 1)) == (std::vector<std::string>{"second"}) &&
              T()->open_tooltip_details(o, &op) == KILN_OK && op.source_frame == 1201,
          "window: new data does not move the open snapshot; opening again changes nothing");
    CHECK(T()->refresh_tooltip_details(o, &op) == KILN_OK && op.ok == 1 && op.source_frame == 1301 &&
              lines_of(read_details(o, 0)) == (std::vector<std::string>{"second"}),
          "window: refresh takes the newer snapshot of the same item");
    fill_view_bytes(g_mem.record, 0x5000, 3, 0xAB, 1, 950, 0, 0);
    g_detail_hook(g_mem.record, 0);
    CHECK(T()->refresh_tooltip_details(o, &op) == KILN_OK && op.ok == 0 && op.reason == KUI_STALE_FRAME &&
              read_details(o, 0).item == 0xAA,
          "window: refresh from another item's snapshot is refused (KUI_STALE_FRAME)");
    CHECK(T()->close_tooltip_details(o) == KILN_OK && T()->close_tooltip_details(o) == KILN_OK &&
              read_details(o, 0).open == 0 && read_details(o, 0).reason == KUI_NO_TOOLTIP,
          "window: close is idempotent");
    T()->open_tooltip_details(o, &op);
    fake::client.session = 8;  // the world was left
    CHECK(read_details(o, 0).open == 0 && read_details(o, 1).ok == 0 && T()->open_tooltip_details(o, &op) == KILN_OK &&
              op.ok == 0,
          "window: a session change closes it and forgets the old snapshot");
    fake::client.session = 7;
    fake::rows.erase("ui.values.tooltip_lines");
    CHECK(T()->open_tooltip_details(o, &op) == KILN_ERR_UNAVAILABLE, "window: the row held -> UNAVAILABLE");
}

void lines_writer_tampering() {
    prime_lines();
    const KilnOwner o = fake::owner("mod:writer-tamper");
    auto r = reg_record();
    T()->tooltip_lines(o, 0,
        [](const KilnUiProviderContext*, const KilnUiItemView*, KilnUiLineWriter* w, void*) -> KilnResult {
            // The public record is borrowed: changing capacity must never enlarge the service's staging array.
            w->capacity = 17;
            for (int i = 0; i < 17; ++i) w->append(w, 0);
            w->status = KUI_REASON_NONE;  // a failed append must stay latched in service-owned state
            return KILN_OK;
        }, nullptr, &r);
    arm_lines();
    fill_view_bytes(g_mem.record, 0x5000, 2, 0xAA, 1, 900, 0, 0);
    g_detail_hook(g_mem.record, 0);
    CHECK(read_details(o, 1).count == 0 && faults_of(kListLines) == 1,
          "writer: edited capacity cannot overrun staging or commit lines, even with cleared status");
}

void retire_during_dispatch() {
    fake::reset();
    const auto a = fake::owner("mod:retirer"), b = fake::owner("mod:retired");
    add_value(a, KUI_SLOT, 0,
        [](const KilnUiProviderContext*, const KilnUiItemView*, const KilnUiBarValue*, KilnUiBarEdit*, void* user) -> KilnResult {
            fake::revoke(*static_cast<KilnOwner*>(user));
            return KILN_OK;
        }, const_cast<KilnOwner*>(&b));
    Script later;
    add_value(b, KUI_SLOT, 0, &scripted, &later);
    run_chain(KUI_SLOT, item_view(1), game_value(KUI_SLOT, 1, 0, 0), {});
    CHECK(later.calls == 0, "revoke: a later provider in an already captured dispatch is never called");
}

void snapshot_lifetimes() {
    prime_lines();
    const auto o = fake::owner("mod:snapshots");
    LinesScript old, replacement;
    old.lines = {"old generation"};
    replacement.lines = {"replacement"};
    const auto h = add_lines(o, 0, &old);
    arm_lines();
    fill_view_bytes(g_mem.record, 0x5000, 2, 0xAA, 1, 900, 0, 0);
    g_detail_hook(g_mem.record, 0);
    KilnUiTooltipOpen op{};
    op.size = sizeof op;
    T()->open_tooltip_details(o, &op);
    T()->unsubscribe(h);
    const auto h2 = add_lines(o, 0, &replacement);  // same count, different registry
    CHECK(read_details(o, 0).open == 0 && read_details(o, 1).ok == 0,
          "snapshot: replacing a provider at the same count invalidates both frozen and latest lines");
    g_detail_hook(g_mem.record, 0);
    T()->open_tooltip_details(o, &op);
    ++fake::client.session;
    T()->refresh_tooltip_details(o, &op);
    CHECK(op.ok == 0, "snapshot: refresh cannot resurrect a previous client session");
    --fake::client.session;
    T()->unsubscribe(h2);
    T()->open_tooltip_details(o, &op);
    CHECK(op.ok == 0, "snapshot: no providers cannot reopen old lines");
    LinesScript empty;
    add_lines(o, 0, &empty);
    g_detail_hook(g_mem.record, 0);
    T()->open_tooltip_details(o, &op);
    CHECK(op.ok == 0, "snapshot: no accepted tooltip lines returns NoTooltip");

    prime_slots();
    const auto s = fake::owner("mod:stale-slots");
    copy(s, 1);  // installs the collector
    arm_slots();
    FakeSlot slot;
    g_frame_script = {desc(&slot, 0x5000, 0, 0xAA, 900)};
    ui_frame(100);
    ++fake::client.session;
    auto stale = copy(s, 1);
    CHECK(stale.frame.ok == 0 && stale.slots[0].occurrence == 0xABABABAB,
          "slots: a world change without a new UI frame cannot return the old session");
    ui_frame(101);
    CHECK(copy(s, 1, 5, 100).frame.ok == 0,
          "slots: the retained previous frame cannot cross client sessions");
}

void holder_model_lifetimes() {
    prime_slots();
    const auto o = fake::owner("mod:holder-lifetimes");
    copy(o, 4);
    arm_slots();
    FakeSlot slot;
    g_frame_script = {desc(&slot, 0x5000, 0, 0xAA, 900), desc(&slot, 0x5001, 0, 0xBB, 901)};
    g_slots_play.set_models({{77, {{0x5000, 0, 0xAA, 1, 900}}}, {77, {{0x5001, 0, 0xBB, 1, 901}}}});
    ui_frame(100);
    const auto before = copy(o, 4);
    CHECK(before.slots[0].page_ordinal == 0 && before.slots[1].page_ordinal == 1,
          "holder: page ordinals span all models of one holder");
    g_slots_play.set_models({});
    ui_frame(101);
    g_slots_play.set_models({{77, {{0x5000, 0, 0xAA, 1, 900}}}});
    ui_frame(102);
    CHECK(copy(o, 4).slots[0].holder_serial != before.slots[0].holder_serial,
          "holder: an empty model snapshot retires every previous holder serial");
}

void lines_need_overlay() {
    prime_lines();
    const auto o = fake::owner("mod:overlay-dependency");
    LinesScript s;
    s.lines = {"line"};
    fake::rows.erase("kiln.ui");
    auto r = reg_record();
    CHECK(T()->tooltip_lines(o, 0, &lines_provider, &s, &r) == KILN_ERR_UNAVAILABLE && fake::raws.empty() && fake::mids.empty(),
          "lines: no overlay backend refuses registration without installing game hooks");
    fake::rows.insert("kiln.ui");
    CHECK(add_lines(o, 0, &s) != 0, "lines: a backend published later allows a retry");
}

void slot_layout_is_independent() {
    prime_bars();
    const auto o = fake::owner("mod:independent-slot");
    fake::constants.erase("ui/bar.label");
    auto r = reg_record();
    CHECK(T()->subscribe(o, KUI_SLOT, 0, &pass, nullptr, &r) == KILN_OK && r.ok,
          "slot: a missing detail-only label offset does not disable slot bars");
    r = reg_record();
    CHECK(T()->subscribe(o, KUI_DETAIL, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE,
          "detail: its missing label offset still refuses safely");
}

void runtime_write_faults() {
    for (uint32_t kind : {uint32_t(KUI_DETAIL), uint32_t(KUI_SLOT)}) {
        prime_bars();
        const auto o = fake::owner("mod:write-fault");
        Script s;
        s.flags = KUI_CURRENT | KUI_MAXIMUM;
        s.current = 12; s.maximum = 24;
        add_value(o, kind, 0, &scripted, &s);
        fill_view_bytes(g_mem.record, 1, 0, 0xAA, 1, 9, 1, 2);
        fill_view_bytes(g_mem.slot_view, 1, 0, 0xAA, 1, 9, 1, 2);
        fill_bar(0.5f, 1, 2);
        size_t attempts = 0;
        env().write = +[](uintptr_t, const void*, size_t) { ++fake::writes; return false; };
        if (kind == KUI_DETAIL) draw_detail(); else draw_slot();
        attempts = fake::writes;
        if (kind == KUI_DETAIL) draw_detail(); else draw_slot();
        auto r = reg_record();
        CHECK(attempts == 1 && fake::writes == attempts && fake::rows_off.size() == 1 &&
              T()->subscribe(o, kind, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE,
              "write fault: bar kind %u stops immediately and stays off", kind);
        fake::install();
    }
    prime_update();
    const auto o = fake::owner("mod:pair-fault");
    Script s; s.flags = KUI_CURRENT; s.current = 37;
    add_value(o, KUI_HEALTH, 0, &scripted, &s);
    add_value(o, KUI_MANA, 0, &scripted, &s);
    CHECK(arm(), "write fault: arm pair test");
    FakePlay p; p.entity(77); p.pair(KUI_HEALTH, 50, 100); p.pair(KUI_MANA, 50, 100);
    env().write = +[](uintptr_t, const void*, size_t) { ++fake::writes; return false; };
    update({{Event::Capture, &p}});
    update({{Event::Capture, &p}});
    CHECK(fake::writes == 1 && fake::rows_off.size() == 1 && !any(KUI_HEALTH) && !any(KUI_MANA),
          "write fault: all HUD kinds stop on the first failed write");
    fake::install();
}

void unknown_layout() {
    prime_update();
    fake::layout_supported = false;
    auto r = reg_record();
    CHECK(T()->subscribe(fake::owner("mod:unknown-exe"), KUI_HEALTH, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE &&
          fake::raws.empty() && fake::mids.empty(), "layout: matching signatures on an unmeasured image install nothing");
}

void write_layout_validation() {
    for (const char* name : {"ui/play.health", "ui/play.healthMax", "ui/play.heldFuel", "ui/play.heldFuelMax"}) {
        for (int64_t bad : {int64_t(-4), int64_t(0x3100), INT64_MAX, int64_t(0x580)}) {
            prime_update();
            fake::constants[name] = bad;
            auto r = reg_record();
            const uint32_t kind = std::strstr(name, "held") ? KUI_HELD : KUI_HEALTH;
            CHECK(T()->subscribe(fake::owner("mod:bad-layout"), kind, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE &&
                  fake::raws.empty() && fake::mids.empty(), "layout: reject %s=%lld before hooking", name, (long long)bad);
        }
    }
}

// The held pair and the pide's stack slot are the build's captures: another place for the pair is taken as the build's
// (shape checked), a pide slot out of an 8-bit rsp displacement's range, or none, is refused.
void moved_layout() {
    // Client 27054636 moved the HUD pairs by 8 (health 0x580, stamina 0x58c, mana 0x5a4) and the iterated entity to
    // +0x20: the captures are the layout (u32 pairs, shape checked), nothing compiled in refuses them.
    prime_update();
    for (const auto& [k, v] : std::map<std::string, int64_t>{{"ui/play.health", 0x580}, {"ui/play.healthMax", 0x584},
                                                           {"ui/play.stamina", 0x58c}, {"ui/play.staminaMax", 0x590},
                                                           {"ui/play.mana", 0x5a4}, {"ui/play.manaMax", 0x5a8},
                                                           {"ui/play.localEntity", 0x20}})
        fake::constants[k] = v;
    auto hud = reg_record();
    CHECK(T()->subscribe(fake::owner("mod:hud-27054636"), KUI_HEALTH, 0, &pass, nullptr, &hud) == KILN_OK && hud.ok &&
              fake::raws.size() == 1 && fake::mids.size() == 1,
          "layout: client 27054636's HUD pairs (+8) install (%zu raw, %zu mid)", fake::raws.size(), fake::mids.size());
    prime_update();
    fake::constants["ui/play.heldFuel"] = 0x2e48;
    fake::constants["ui/play.heldFuelMax"] = 0x2e4c;
    auto r = reg_record();
    CHECK(T()->subscribe(fake::owner("mod:held-moved"), KUI_HELD, 0, &pass, nullptr, &r) == KILN_OK && fake::mids.size() == 2,
          "layout: a held pair at another place of the build installs (%zu mid)", fake::mids.size());
    for (int64_t bad : {int64_t(0), int64_t(-1), int64_t(0x100)}) {
        prime_update();
        fake::constants["ui/held.pide_stack"] = bad;
        r = reg_record();
        CHECK(T()->subscribe(fake::owner("mod:bad-pide"), KUI_HELD, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE &&
                  fake::mids.empty(),
              "layout: reject ui/held.pide_stack=%lld before hooking", (long long)bad);
    }
    prime_update();
    fake::constants.erase("ui/held.pide_stack");
    r = reg_record();
    CHECK(T()->subscribe(fake::owner("mod:no-pide"), KUI_HELD, 0, &pass, nullptr, &r) == KILN_ERR_UNAVAILABLE &&
              fake::mids.empty(),
          "layout: the held kind needs ui/held.pide_stack");
}

#include "ui_values_gemforge_test.inc"
#include "ui_values_sockets_test.inc"
#include "ui_values_sources_test.inc"
#include "ui_values_tooltip_test.inc"
#include "ui_values_detail_server_test.inc"
#include "ui_values_perks_test.inc"
#include "ui_item_detail_test.inc"
#include "ui_native_tints_test.inc"
#include "ui_native_chest_test.inc"
#include "ui_native_hudline_test.inc"
#include "ui_native_confirm_test.inc"
#include "ui_native_entity_screens_test.inc"
#include "ui_native_screenrows_test.inc"
#include "ui_native_entity_nav_test.inc"
#include "ui_native_damagenumbers_test.inc"
#include "ui_native_enemybars_test.inc"
#include "ui_native_playerbars_test.inc"
#include "ui_slot_subscription_compat_test.inc"
#include "ui_values_gate_test.inc"
#include "ui_values_gate_remove_test.inc"

void perf_regression_tests() {
    // 1. EnemyBars: coalesce contiguous entry reads into 1 env().read (plus 1 for setting flag) and fall back cleanly.
    {
        fake::reset();
        enemybars_reset_for_tests();
        ebtest::install_sigdb();
        ebtest::g_open_features.insert("ui.enemy_bars");
        env().feature_open = [](const char* n) { return n && ebtest::g_open_features.count(n) != 0; };
        const auto* T_eb = enemybars_table();
        KilnUiEnemyBarsStatus st{};
        st.size = sizeof(st);
        CHECK(T_eb->prepare(&st) == KILN_OK && st.ready == 1, "perf enemybars: prepared");
        auto hk_frame = ebtest::installed_frame_hook();
        auto hk_widgets = ebtest::installed_widgets_hook();
        ebtest::FakeWidgetBlock w;
        ebtest::setup_widget(w, 701, KILN_UI_ENEMYBAR_KIND_HOSTILE, 80, 100, 15, 0, 320.0f, 180.0f, false, 1.0f, 1.0f);
        ebtest::g_frame_widgets = {&w};
        ebtest::g_game_hostile_hide = 0;

        static uint32_t eb_entry_reads = 0;
        static uintptr_t eb_entry_lo = 0, eb_entry_hi = 0;
        static decltype(env().read) eb_prev_read = nullptr;
        eb_entry_reads = 0;
        eb_entry_lo = w.entry();
        eb_entry_hi = w.entry() + sizeof(w.mem);
        eb_prev_read = env().read;
        env().read = [](void* dst, uintptr_t src, size_t n) {
            if (src >= eb_entry_lo && src < eb_entry_hi) ++eb_entry_reads;
            return eb_prev_read(dst, src, n);
        };
        hk_frame(reinterpret_cast<void*>(ebtest::g_ui_sys + 0x10), nullptr);
        hk_widgets(nullptr);
        env().read = eb_prev_read;

        KilnUiEnemyBarSnapshot snaps[4]{};
        uint32_t snap_count = 0;
        uint64_t frame_num = 0;
        CHECK(T_eb->copy_live(snaps, 4, &snap_count, &frame_num) == KILN_OK && snap_count == 1 && snaps[0].entity == 701 &&
                  snaps[0].health == 80 && snaps[0].level == 15 && ebtest::eb_near(snaps[0].canvas_x, 320.0f) &&
                  ebtest::eb_near(snaps[0].canvas_y, 180.0f),
              "perf enemybars: coalesced read captures all bar fields accurately");
        CHECK(eb_entry_reads == 1,
              "perf enemybars: 14 entry reads coalesced into 1 SEH block copy");

        // Fallback when an unused padding byte inside the entry span is unreadable.
        fake::unreadable.insert(w.entry() + 0x04);
        hk_frame(reinterpret_cast<void*>(ebtest::g_ui_sys + 0x10), nullptr);
        hk_widgets(nullptr);
        fake::unreadable.erase(w.entry() + 0x04);
        CHECK(T_eb->copy_live(snaps, 4, &snap_count, &frame_num) == KILN_OK && snap_count == 1 && snaps[0].entity == 701 &&
                  snaps[0].health == 80 && ebtest::eb_near(snaps[0].canvas_x, 320.0f),
              "perf enemybars: fallback individual reads work when block copy fails");
        enemybars_reset_for_tests();
    }

    // 2. DamageNumbers: coalesce hit_buf + entry_id and rbp-relative reads per damage number with fallback.
    {
        dntest::reset_dn();
        dntest::install_sigdb();
        const auto* T_dn = damagenumbers_table();
        KilnUiDamageNumbersStatus st{};
        st.size = sizeof(st);
        CHECK(T_dn->prepare(&st) == KILN_OK && st.ready == 1, "perf damagenumbers: prepared");
        auto hk_frame = dntest::find_frame_hook();
        auto hk_do_all = dntest::find_do_all_hook();
        for (auto& r : fake::raws) {
            if (r.target == dntest::kSymGameUiFrame && r.original) {
                static auto orig_f = [](void*, void*) {};
                *r.original = reinterpret_cast<void*>(+orig_f);
            }
            if (r.target == dntest::kSymDoAll && r.original) *r.original = reinterpret_cast<void*>(&dntest::fake_game_do_all);
        }
        dntest::DrawSpec spec{};
        spec.game_instance_id = 4242;
        spec.health_change = -250;
        dntest::g_frame_draws = {spec};

        static uint32_t dn_reads = 0;
        static decltype(env().read) dn_prev_read = nullptr;
        dn_reads = 0;
        dn_prev_read = env().read;
        env().read = [](void* dst, uintptr_t src, size_t n) {
            ++dn_reads;
            return dn_prev_read(dst, src, n);
        };
        hk_frame(reinterpret_cast<void*>(dntest::g_ui_sys + 0x10), nullptr);
        hk_do_all(nullptr);
        env().read = dn_prev_read;

        KilnUiDamageNumberSnapshot snaps[4]{};
        uint32_t snap_count = 0;
        uint64_t frame_num = 0;
        CHECK(T_dn->copy_live(snaps, 4, &snap_count, &frame_num) == KILN_OK && snap_count == 1 &&
                  snaps[0].game_instance_id == 4242 && snaps[0].amount == 250 && snaps[0].health_change == -250,
              "perf damagenumbers: coalesced reads capture damage number fields accurately");
        // Expect: read_frame_context (<=2: now_ns + coalesced sys) + handle_after_anim (entry + rbp + parent_pos = 3)
        // + apply_label_decisions (rbx = 1) => <= 6 total reads per frame with 1 number (was 16).
        CHECK(dn_reads <= 6, "perf damagenumbers: coalesced reads cut per-number SEH copies to <= 6 total");
        damagenumbers_reset_for_tests();
    }

    // 3. Slots holders: batch-read contiguous view arrays in 64-view chunks instead of 1 SEH read per view.
    {
        prime_slots();
        const KilnOwner o = fake::owner("mod:slots-perf");
        uint32_t req = 0;
        KilnUiSlotsFrame fr{};
        fr.size = sizeof(fr);
        CHECK(T()->copy_slots(o, 0, 0, &fr, nullptr, 0, &req) == KILN_OK && arm_slots(), "perf slots: installed");

        std::vector<FakePlay::V> many;
        many.reserve(150);
        for (uint32_t i = 0; i < 150; ++i) many.push_back(FakePlay::V{0x7000 + (i / 10), static_cast<uint8_t>(i % 10), 0xAA, 1, 900 + i});
        g_slots_play.set_models({{77, many}});
        FakeSlot s0, s1;
        g_frame_script = {desc(&s0, 0x7000, 0, 0xAA, 900), desc(&s1, 0x700E, 0, 0xAA, 1040)};

        static uint32_t view_array_reads = 0;
        static uintptr_t view_lo = 0, view_hi = 0;
        static decltype(env().read) sl_prev_read = nullptr;
        view_array_reads = 0;
        view_lo = addr(g_slots_play.views[0].data());
        view_hi = view_lo + g_slots_play.views[0].size();
        sl_prev_read = env().read;
        env().read = [](void* dst, uintptr_t src, size_t n) {
            if (src >= view_lo && src < view_hi) ++view_array_reads;
            return sl_prev_read(dst, src, n);
        };
        ui_frame(801);
        env().read = sl_prev_read;

        auto got = copy(o, 8);
        CHECK(got.rc == KILN_OK && got.frame.ok == 1 && got.frame.count == 2 &&
                  got.slots[0].holder == 77 && got.slots[0].page_ordinal == 0 &&
                  got.slots[1].holder == 77 && got.slots[1].page_ordinal == 14,
              "perf slots: batched view reads preserve holder and page ordinals across 150 views");
        CHECK(view_array_reads == 3,
              "perf slots: 150 views read in 3 batched SEH calls (64+64+22), not 150");
    }

    // 4. Native tints: skip descriptor swap when rgba is unchanged, avoid redundant view pointer read, fast-exit when empty.
    {
        fake::reset();
        prime_bars();
        fake::rows.insert("ui.slots.tint");
        fake::symbols["ui/SlotAppearance"] = 0x140d1a430;
        fake::constants["ui/slot.tint"] = 0x48;
        fake::constants["ui/slot.appearanceEnd"] = 0x8c;
        set_installer(kListTints, &install_tints);
        env().call_tint = [](KilnUiTintFn fn, const KilnUiItemView* v, uint32_t* rgba, void* u, KilnResult* rc) {
            try { *rc = fn(v, rgba, u); return true; } catch (...) { return false; }
        };
        static void* last_desc = nullptr;
        auto capture_desc = [](void*, void* d, void*, void*) { last_desc = d; };
        const auto* t = tints_table();
        const KilnOwner o = fake::owner("mod:tint-perf");
        auto r = reg_record();
        auto noop_tint = [](const KilnUiItemView*, uint32_t*, void*) -> KilnResult { return KILN_OK; };
        CHECK(t->subscribe(o, 0, +noop_tint, nullptr, &r) == KILN_OK && r.ok, "perf tints: noop rule subscribed");
        g_tint_next = +capture_desc;
        uint8_t view[0x48]{};
        fill_view_bytes(view, 0x5000, 2, 0xAA, 4, 900, 0, 0);
        uint8_t descriptor[0x90]{};
        put(descriptor, 0, addr(view));
        put(descriptor, 0x48, uint32_t{0xff112233});
        put(descriptor, 0x4c, 0.75f);
        uint8_t output[0x98]{};

        last_desc = nullptr;
        hk_tint_options(output, descriptor, nullptr, nullptr);
        CHECK(last_desc == descriptor,
              "perf tints: unchanged rgba passes original descriptor (no swap)");

        // Item-filtered provider for a different item skips complete_slot_view and descriptor swap.
        t->unsubscribe(r.handle);
        auto r_other = reg_record();
        CHECK(t->subscribe(o, 0xBB, &tint_rule, reinterpret_cast<void*>(0x12345678), &r_other) == KILN_OK && r_other.ok,
              "perf tints: filtered rule subscribed");
        static uint32_t tint_reads = 0;
        static decltype(env().read) tint_prev_read = nullptr;
        tint_reads = 0;
        tint_prev_read = env().read;
        env().read = [](void* dst, uintptr_t src, size_t n) {
            ++tint_reads;
            return tint_prev_read(dst, src, n);
        };
        last_desc = nullptr;
        hk_tint_options(output, descriptor, nullptr, nullptr);
        env().read = tint_prev_read;
        CHECK(last_desc == descriptor && tint_reads == 2,
              "perf tints: non-matching item uses 2 reads (descriptor + view) and keeps original descriptor");

        // Unsubscribing all rules yields 0 env().read calls on idle hook.
        t->unsubscribe(r_other.handle);
        tint_reads = 0;
        env().read = [](void* dst, uintptr_t src, size_t n) {
            ++tint_reads;
            return tint_prev_read(dst, src, n);
        };
        last_desc = nullptr;
        hk_tint_options(output, descriptor, nullptr, nullptr);
        env().read = tint_prev_read;
        CHECK(last_desc == descriptor && tint_reads == 0,
              "perf tints: empty provider list fast-exits with 0 SEH reads");
    }
}

// ---- 1B review, tests to add 1-3: each coalesced read falls back to the reads it replaced, with the same result ----
// A read refused at exactly a block's length (every other read served) is a fault inside the block. The lengths are
// the service's own (read after prepare), and they are checked to be apart from every single read they replaced.
namespace fallback {
size_t g_lens[6] = {};
size_t g_len_count = 0;
uintptr_t g_lo = 0, g_hi = 0;  // the refused block's source lies in [lo, hi) (hi 0: anywhere)
uint32_t g_refused = 0;
uintptr_t g_far = 0;  // a byte whose reads are counted
uint32_t g_far_reads = 0;
// damagenumbers: the stack block's source, and draw_params' single read refused too
size_t g_rbp_len = 0;
uintptr_t g_rbp_src = 0;
int64_t g_dp_rel = 0;
bool g_fault_dp = false;
uint32_t g_dp_refused = 0;
decltype(env().read) g_prev = nullptr;

bool refusing_read(void* dst, uintptr_t src, size_t n) {
    if (g_far && g_far >= src && g_far < src + n) ++g_far_reads;
    if (g_rbp_len && n == g_rbp_len) g_rbp_src = src;
    for (size_t i = 0; i < g_len_count; ++i) {
        if (g_lens[i] == n && (g_hi == 0 || (src >= g_lo && src < g_hi))) {
            ++g_refused;
            return false;
        }
    }
    if (g_fault_dp && g_rbp_src && n == sizeof(uint32_t) && src == g_rbp_src + static_cast<uintptr_t>(g_dp_rel)) {
        ++g_dp_refused;
        return false;
    }
    return g_prev(dst, src, n);
}
void arm(std::initializer_list<size_t> lens, uintptr_t lo = 0, uintptr_t hi = 0) {
    g_len_count = 0;
    for (size_t l : lens) g_lens[g_len_count++] = l;
    g_lo = lo;
    g_hi = hi;
    g_refused = g_far_reads = g_dp_refused = 0;
    g_rbp_src = 0;
    g_prev = env().read;
    env().read = &refusing_read;
}
void disarm() {
    env().read = g_prev;
    g_len_count = 0;
    g_far = 0;
    g_rbp_len = 0;
    g_fault_dp = false;
}
}  // namespace fallback

bool same_bar(const KilnUiEnemyBarSnapshot& a, const KilnUiEnemyBarSnapshot& b) {
    return a.size == b.size && a.snapshot_flags == b.snapshot_flags && a.entity == b.entity && a.kind == b.kind &&
           a.health == b.health && a.max_health == b.max_health && a.level == b.level && a.screen_x == b.screen_x &&
           a.screen_y == b.screen_y && a.canvas_x == b.canvas_x && a.canvas_y == b.canvas_y && a.alpha == b.alpha &&
           a.scale == b.scale;
}
bool same_dn_event(const KilnUiDamageNumberEvent& a, const KilnUiDamageNumberEvent& b) {
    return a.size == b.size && a.event_flags == b.event_flags && a.id == b.id && a.game_instance_id == b.game_instance_id &&
           a.target == b.target && a.part == b.part && a.attacker == b.attacker && a.source == b.source &&
           a.impact_id == b.impact_id && a.health_change == b.health_change && a.hit_flags == b.hit_flags &&
           a.weapon_category == b.weapon_category && a.damage_types == b.damage_types && a.hit_reaction == b.hit_reaction &&
           a.attack_category == b.attack_category && a.is_immune == b.is_immune &&
           a.is_resource_change == b.is_resource_change && a.original_text_len == b.original_text_len &&
           std::memcmp(a.original_text, b.original_text, a.original_text_len) == 0 &&
           std::memcmp(&a.world_pos, &b.world_pos, sizeof a.world_pos) == 0;
}
bool same_dn_snapshot(const KilnUiDamageNumberSnapshot& a, const KilnUiDamageNumberSnapshot& b) {
    return a.size == b.size && a.snapshot_flags == b.snapshot_flags && a.id == b.id &&
           a.game_instance_id == b.game_instance_id && a.target == b.target && a.part == b.part &&
           a.attacker == b.attacker && a.source == b.source && a.impact_id == b.impact_id &&
           a.health_change == b.health_change && a.hit_flags == b.hit_flags && a.weapon_category == b.weapon_category &&
           a.damage_types == b.damage_types && a.hit_reaction == b.hit_reaction && a.attack_category == b.attack_category &&
           a.is_immune == b.is_immune && a.is_resource_change == b.is_resource_change && a.rgba == b.rgba &&
           std::memcmp(&a.world_pos, &b.world_pos, sizeof a.world_pos) == 0 && a.screen_x == b.screen_x &&
           a.screen_y == b.screen_y && a.canvas_x == b.canvas_x && a.canvas_y == b.canvas_y &&
           a.age_seconds == b.age_seconds && a.duration_seconds == b.duration_seconds && a.alpha == b.alpha &&
           a.scale == b.scale && a.text_len == b.text_len && std::memcmp(a.text, b.text, a.text_len) == 0;
}
bool same_drawn(const dntest::FrameRunResult& a, const dntest::FrameRunResult& b) {
    bool labels = true;
    for (int s = 0; s < 5; ++s)
        labels = labels && a.labels[s].drawn == b.labels[s].drawn && a.labels[s].text == b.labels[s].text &&
                 a.labels[s].obj_color == b.labels[s].obj_color && a.labels[s].obj_color2 == b.labels[s].obj_color2 &&
                 a.labels[s].obj_flags == b.labels[s].obj_flags && a.labels[s].obj_bits == b.labels[s].obj_bits;
    return labels && a.drew == b.drew && a.text_drawn == b.text_drawn && a.obj_color == b.obj_color &&
           a.obj_color_scale == b.obj_color_scale && a.obj_color2 == b.obj_color2 &&
           a.obj_color2_scale == b.obj_color2_scale && a.obj_flags == b.obj_flags && a.obj_flags2 == b.obj_flags2 &&
           a.obj_bits == b.obj_bits && a.anim_alpha_after == b.anim_alpha_after && a.imm_alpha_after == b.imm_alpha_after;
}
bool same_slot(const KilnUiVisibleSlotV2& a, const KilnUiVisibleSlotV2& b) {
    return a.available == b.available && std::memcmp(&a.outer_ui, &b.outer_ui, sizeof a.outer_ui) == 0 &&
           std::memcmp(&a.inner_ui, &b.inner_ui, sizeof a.inner_ui) == 0 &&
           std::memcmp(a.native_state, b.native_state, sizeof a.native_state) == 0 &&
           a.inventory_page == b.inventory_page && a.slot_index == b.slot_index && a.item == b.item &&
           a.count == b.count && a.holder == b.holder && a.holder_flags == b.holder_flags &&
           a.page_ordinal == b.page_ordinal;
}

// The game's ItemSlot result buffer at a fixed address (game_frame's own is on its stack), so a test can refuse exactly
// the result block's read.
uint8_t g_slot_result[0x20];
void game_frame_fixed_out(void*, void*) {
    for (FakeSlotDesc* d : g_frame_script) g_slot_hook(g_slot_result, d, nullptr, nullptr);
}
void KILN_CALL v1_slots_into(const KilnUiSlotsFrame*, const KilnUiVisibleSlot* records, uint32_t count, void* user) {
    auto* out = static_cast<std::vector<ReleasedVisibleSlot013>*>(user);
    out->resize(count);
    std::memcpy(out->data(), records, count * sizeof(ReleasedVisibleSlot013));
}

void perf_fallback_tests() {
    // ---- 1. EnemyBars ----
    {
        fake::reset();
        enemybars_reset_for_tests();
        ebtest::install_sigdb();
        ebtest::g_open_features.insert("ui.enemy_bars");
        env().feature_open = [](const char* n) { return n && ebtest::g_open_features.count(n) != 0; };
        const auto* T_eb = enemybars_table();
        KilnUiEnemyBarsStatus st{};
        st.size = sizeof(st);
        CHECK(T_eb->prepare(&st) == KILN_OK && st.ready == 1, "fallback enemybars: prepared");
        static ebtest::RawFrameFn s_frame = nullptr;
        static ebtest::RawDoCachedFn s_widgets = nullptr;
        s_frame = ebtest::installed_frame_hook();
        s_widgets = ebtest::installed_widgets_hook();
        static ebtest::FakeWidgetBlock w;
        // a clamped bar with its own fade and scale, so every field the block carries is in the snapshot
        ebtest::setup_widget(w, 702, KILN_UI_ENEMYBAR_KIND_HOSTILE, 55, 120, 22, 0, 400.0f, 250.0f, true, 0.9f, 1.25f);
        ebtest::g_frame_widgets = {&w};
        ebtest::g_game_hostile_hide = 0;
        auto frame = [T_eb](KilnUiEnemyBarSnapshot* out, uint32_t* count) {
            s_frame(reinterpret_cast<void*>(ebtest::g_ui_sys + 0x10), nullptr);
            s_widgets(nullptr);
            uint64_t frame_num = 0;
            *count = 0;
            return T_eb->copy_live(out, 4, count, &frame_num) == KILN_OK;
        };
        const auto& span = kiln::uivalues::eb_impl::g_entry_span;
        KilnUiEnemyBarSnapshot a[4]{}, b[4]{};
        uint32_t na = 0, nb = 0;
        const bool ok_a = frame(a, &na);
        CHECK(ok_a && na == 1 && span.ok && span.len > sizeof(int64_t),
              "fallback enemybars: the block path draws the bar (and the span is longer than any field)");
        fallback::arm({span.len}, w.entry(), w.entry() + sizeof w.mem);
        const bool ok_b = frame(b, &nb);
        fallback::disarm();
        CHECK(ok_b && fallback::g_refused == 1 && nb == 1 && same_bar(a[0], b[0]),
              "fallback enemybars: the entry block refused, the single reads give the same bar field by field");

        // entity 0 with the block's far end unmapped: the fallback reads the entity first and stops there (no bar; the
        // far end touched only by the refused block), as before the block.
        ebtest::setup_widget(w, 0, KILN_UI_ENEMYBAR_KIND_HOSTILE, 55, 120, 22, 0, 400.0f, 250.0f, true, 0.9f, 1.25f);
        const uintptr_t far_end = w.entry() + span.start + span.len - 1;
        fake::unreadable.insert(far_end);
        fallback::g_far = far_end;
        fallback::arm({});
        const bool ok_c = frame(b, &nb);
        const uint32_t far_reads = fallback::g_far_reads;
        fallback::disarm();
        fake::unreadable.erase(far_end);
        CHECK(ok_c && nb == 0 && far_reads == 1,
              "fallback enemybars: entity 0 behind an unmapped far end: no bar, only the block touched it");
        enemybars_reset_for_tests();
    }

    // ---- 2. DamageNumbers: hit+id, the stack, the UI system, the instance and the text object blocks ----
    {
        struct Capture {
            int calls = 0;
            KilnUiDamageNumberEvent ev{};
        };
        static Capture cap;
        struct Out {
            bool ok = false;
            KilnUiDamageNumberEvent ev{};
            KilnUiDamageNumberSnapshot snap{};
            uint32_t snaps = 0;
            dntest::FrameRunResult drawn{};
            uint32_t refused = 0, dp_refused = 0;
        };
        // mode 0: every read served; 1: every block refused; 2: every block and draw_params' own read refused
        auto run = [](int mode) {
            Out o;
            dntest::reset_dn();
            dntest::install_sigdb();
            const auto* T_dn = damagenumbers_table();
            KilnUiDamageNumbersStatus st{};
            st.size = sizeof st;
            if (T_dn->prepare(&st) != KILN_OK || st.ready != 1) return o;
            cap = Capture{};
            KilnHandle h = 0;
            T_dn->subscribe(
                fake::owner("mod:dn-fallback"), 0,
                [](const KilnUiDamageNumberEvent* ev, KilnUiDamageNumberEdit* ed, void* u) {
                    auto* c = static_cast<Capture*>(u);
                    ++c->calls;
                    c->ev = *ev;
                    ed->edit_flags |= KILN_UI_DMG_EDIT_COLOR;  // the text object's colour write (its block)
                    ed->rgba = 0x10203080u;
                },
                &cap, &h);
            dntest::DrawSpec hit{};
            hit.game_instance_id = 4243;
            hit.health_change = -250;
            hit.draw_amount = 251;  // the game's display amount on the stack, apart from |health_change|
            dntest::g_frame_draws = {hit};
            dntest::set_now_ns(2000000000LL);
            if (mode) {
                namespace dn = kiln::uivalues::dn;
                fallback::arm({dn::g_l.hit_size + sizeof(uint64_t), dn::g_rbp_span.len, dn::g_sys_span.len,
                               dn::g_inst_span.len, dn::g_obj_span.len});
                fallback::g_rbp_len = dn::g_rbp_span.len;
                fallback::g_dp_rel = dn::g_l.draw_params - dn::g_rbp_span.start;
                fallback::g_fault_dp = mode == 2;
            }
            dntest::run_one_frame();
            if (mode) {
                o.refused = fallback::g_refused;
                o.dp_refused = fallback::g_dp_refused;
                fallback::disarm();
            }
            o.ok = cap.calls == 1 && dntest::g_frame_results.size() == 1;
            o.ev = cap.ev;
            if (!dntest::g_frame_results.empty()) o.drawn = dntest::g_frame_results[0];
            KilnUiDamageNumberSnapshot snaps[4]{};
            uint64_t frame_num = 0;
            T_dn->copy_live(snaps, 4, &o.snaps, &frame_num);
            o.snap = snaps[0];
            return o;
        };
        const Out n = run(0);
        {
            namespace dn = kiln::uivalues::dn;
            const size_t lens[] = {dn::g_l.hit_size + sizeof(uint64_t), dn::g_rbp_span.len, dn::g_sys_span.len,
                                   dn::g_inst_span.len, dn::g_obj_span.len};
            bool apart = dn::g_rbp_span.ok && dn::g_sys_span.ok && dn::g_inst_span.ok && dn::g_obj_span.ok;
            // the single reads they replaced: 1, 2, 4, 8 and 16 bytes, the 5 label stamps (40) and the hit alone
            for (size_t l : lens)
                apart = apart && l > 16 && l != sizeof(int64_t) * KILN_UI_DMG_LABEL_COUNT && l != dn::g_l.hit_size;
            CHECK(n.ok && n.snaps == 1 && n.ev.amount == 251 && apart,
                  "fallback damagenumbers: the block path's event (the stack's display amount), and every block length is apart from the single reads");
        }
        const Out b = run(1);
        CHECK(b.ok && b.refused >= 3 && b.snaps == 1 && same_dn_event(n.ev, b.ev) && b.ev.amount == 251 &&
                  same_dn_snapshot(n.snap, b.snap) && b.snap.amount == 251 && same_drawn(n.drawn, b.drawn),
              "fallback damagenumbers: every block refused, the single reads give the same event, snapshot and drawing");
        const Out d = run(2);
        // draw_params unreadable too: the amount is |health_change|, and so is the text Kiln reports (it prints the
        // amount it read); the game draws its own label, so the drawing is the same
        KilnUiDamageNumberEvent want_ev = n.ev;
        KilnUiDamageNumberSnapshot want_snap = n.snap;
        std::memcpy(want_ev.original_text, "250", 4);
        want_ev.original_text_len = 3;
        std::memcpy(want_snap.text, "250", 4);
        want_snap.text_len = 3;
        CHECK(d.ok && d.dp_refused == 1 && d.ev.amount == 250 && d.snap.amount == 250,
              "fallback damagenumbers: draw_params unreadable as well: the amount is |health_change|");
        CHECK(same_dn_event(want_ev, d.ev) && same_dn_snapshot(want_snap, d.snap),
              "fallback damagenumbers: draw_params unreadable as well: the text is that amount, the rest the same");
        CHECK(same_drawn(n.drawn, d.drawn), "fallback damagenumbers: draw_params unreadable as well: the same drawing");
        damagenumbers_reset_for_tests();
    }

    // ---- 3. Slots ----
    {
        prime_slots();
        const KilnOwner o = fake::owner("mod:slots-fallback");
        uint32_t req = 0;
        KilnUiSlotsFrame fr{};
        fr.size = sizeof(fr);
        CHECK(T()->copy_slots(o, 0, 0, &fr, nullptr, 0, &req) == KILN_OK && arm_slots(), "fallback slots: installed");
        for (const auto& r : fake::raws)
            if (r.label == "ui.values/GameUiFrame") *r.original = reinterpret_cast<void*>(&game_frame_fixed_out);

        // a. The ItemSlot result block refused, its two single reads served: the same rect and state bits per slot.
        FakeSlot good, flat;
        flat.outer[2] = 0.0f;  // no width: never an outer rect, still a native state
        flat.state[0] = 7;
        flat.state[15] = 9;
        g_frame_script = {desc(&good, 0x5000, 0, 0xAA, 900), desc(&flat, 0x5001, 3, 0, 0)};
        ui_frame(901);
        const auto a = copy(o, 8);
        fallback::arm({static_cast<size_t>(kiln::uivalues::g_sl.result_bytes)}, addr(g_slot_result), addr(g_slot_result) + 1);
        ui_frame(902);
        const uint32_t refused = fallback::g_refused;
        fallback::disarm();
        const auto b = copy(o, 8);
        CHECK(a.rc == KILN_OK && a.frame.count == 2 && (a.slots[0].available & KUI_OUTER_RECT) &&
                  !(a.slots[1].available & KUI_OUTER_RECT) && (a.slots[1].available & KUI_NATIVE_STATE) &&
                  a.slots[1].native_state[0] == 7 && a.slots[1].native_state[15] == 9,
              "fallback slots: the block path: a rect where there is one, the native state always");
        CHECK(b.rc == KILN_OK && b.frame.count == 2 && refused == 2 && same_slot(a.slots[0], b.slots[0]) &&
                  same_slot(a.slots[1], b.slots[1]),
              "fallback slots: the result block refused, the rect and state reads give the same slots");

        // b. A fault in the middle of read_holders' second 64-view chunk: no holder for any slot that frame (the first
        //    chunk's pages are not kept), and the next frame has them again.
        std::vector<FakePlay::V> many;
        for (uint32_t i = 0; i < 150; ++i) many.push_back(FakePlay::V{0x7000 + (i / 10), static_cast<uint8_t>(i % 10), 0xAA, 1, 900 + i});
        g_slots_play.set_models({{77, many}});
        FakeSlot s0, s1;
        g_frame_script = {desc(&s0, 0x7000, 0, 0xAA, 900), desc(&s1, 0x700E, 0, 0xAA, 1040)};
        ui_frame(903);
        const auto c = copy(o, 8);
        const uintptr_t bad = addr(g_slots_play.views[0].data()) + 100 * 0x48 + 8;  // view 100: the second chunk
        fake::unreadable.insert(bad);
        ui_frame(904);
        fake::unreadable.erase(bad);
        const auto d = copy(o, 8);
        ui_frame(905);
        const auto e = copy(o, 8);
        CHECK(c.rc == KILN_OK && c.slots[0].holder == 77 && c.slots[0].page_ordinal == 0 && c.slots[1].holder == 77 &&
                  c.slots[1].page_ordinal == 14,
              "fallback slots: holders and ordinals across three view chunks");
        CHECK(d.rc == KILN_OK && d.frame.ok == 1 && d.frame.count == 2 && d.slots[0].holder == 0 &&
                  d.slots[0].holder_flags == 0 && d.slots[1].holder == 0 && d.slots[1].holder_flags == 0,
              "fallback slots: a fault inside the second chunk: no holder at all that frame (no partial map)");
        CHECK(e.rc == KILN_OK && e.slots[0].holder == 77 && e.slots[1].page_ordinal == 14,
              "fallback slots: the next frame's holders are back");

        // c. A model with no views next to one with views: the second model's pages map to its own holder.
        g_slots_play.set_models({{77, {}}, {99, {{0x6000, 0, 0xBB, 1, 0}, {0x6001, 0, 0, 0, 0}}}});
        g_frame_script = {desc(&s0, 0x6001, 0, 0, 0)};
        ui_frame(906);
        const auto f = copy(o, 8);
        CHECK(f.rc == KILN_OK && f.frame.count == 1 && f.slots[0].holder == 99 && f.slots[0].page_ordinal == 1,
              "fallback slots: a model with no views leaves the next model's holders and ordinals right");

        // d. Two released (0.2.13) providers in one frame: the legacy array is built once and both get it, right.
        g_slots_play.set_models({{77, {{0x5000, 0, 0xAA, 1, 900}, {0x5001, 0, 0, 0, 0}}}, {99, {{0x6000, 0, 0xBB, 1, 0}}}});
        g_frame_script = {desc(&s0, 0x5000, 0, 0xAA, 900), desc(&s1, 0x6000, 0, 0xBB, 950)};
        static std::vector<ReleasedVisibleSlot013> seen_a, seen_b;
        seen_a.clear();
        seen_b.clear();
        auto ra = reg_record(), rb = reg_record();
        CHECK(T()->subscribe_slots(fake::owner("mod:v1-a"), &v1_slots_into, &seen_a, &ra) == KILN_OK && ra.ok &&
                  T()->subscribe_slots(fake::owner("mod:v1-b"), &v1_slots_into, &seen_b, &rb) == KILN_OK && rb.ok,
              "fallback slots: two released providers subscribed");
        ui_frame(907);
        CHECK(seen_a.size() == 2 && seen_b.size() == 2 &&
                  std::memcmp(seen_a.data(), seen_b.data(), 2 * sizeof(ReleasedVisibleSlot013)) == 0 &&
                  seen_a[0].item == 0xAA && seen_a[1].item == 0xBB && seen_a[0].size == 112 && seen_a[1].size == 112 &&
                  seen_a[1].holder == 99,
              "fallback slots: both released providers get the same, correct 112-byte records");
        T()->unsubscribe(ra.handle);
        T()->unsubscribe(rb.handle);
    }
}
}  // namespace

int main() {
    fake::install();
    gemforge_tests();
    sockets_tests();
    sources_tests();
    runtime_write_faults();
    write_layout_validation();
    moved_layout();
    unknown_layout();
    table_and_arguments();
    quota();
    order_and_queued_changes();
    faults();
    text_store();
    text_rate_and_budgets();
    text_through_providers();
    text_latch();
    bars_install_and_view();
    bars_synthetic();
    bars_chain_writes();
    bars_slot_zero();
    bars_labels();
    bars_kinds_alone();
    update_install();
    update_hud();
    update_entities();
    update_recursion();
    update_held();
    update_stage();
    changes_basics();
    changes_reset_and_hud();
    changes_eviction_and_faults();
    changes_from_the_bars();
    slots_basics();
    slots_result_from_build();
    slots_budget_and_nesting();
    slots_holders();
    slots_chest_server_entity();
    clicks_basics();
    clicks_mapping_and_slot_at();
    clicks_across_a_session_change();
    clicks_without_kiln_ui();
    screen_view_chest_and_backpack();
    mapping_across_resolutions();
    lines_collect();
    lines_window();
    retire_during_dispatch();
    snapshot_lifetimes();
    holder_model_lifetimes();
    lines_need_overlay();
    slot_layout_is_independent();
    lines_writer_tampering();
    tooltip_tests();
    detail_server_tests();
    perks_tests();
    item_detail_tests();
    native_tints_tests();
    native_tints_build_tests();
    native_tints_perf_and_reentrancy_tests();
    native_chest_tests();
    native_hudline_tests();
    native_confirm_tests();
    native_entity_screens_tests();
    native_screenrows_tests();
    native_entity_nav_tests();
    dntest::native_damagenumbers_tests();
    ebtest::native_enemybars_tests();
    pbtest::native_playerbars_tests();
    slot_subscription_compat_tests();
    gate_noted_tests();
    gate_remove_tests();
    perf_regression_tests();
    perf_fallback_tests();
    std::printf(g_fail ? "%d FAILED\n" : "all passed\n", g_fail);
    return g_fail ? 1 : 0;
}
