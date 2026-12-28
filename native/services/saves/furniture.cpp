// SPDX-License-Identifier: MIT
// gate: binder saves (furniture the game has that holds items: which writer a placed piece goes to, and what a box of the file becomes)
// gate: raw-function mid-hooks at saves/ChestReaderCreate (template and parts) and saves/FurnitureWriteResult (refuse an incomplete snapshot)
//
// Four hooks, put in with the first piece that gets storage and never before (docs/kiln/services/saves.md, docs/re/saves.md):
//  - saves/FurnitureWriteResult (mid): stop an incomplete snapshot before the game opens a file
//  - saves.writePiece (override): a piece that holds something goes to the chests' writer, and its record names one of the game's boxes
//  - saves/ChestReaderCreate (mid): such a box is made as the piece it was, with the parts a chest has beyond it
//  - gameplay.pickUpProp (before): the game's undo, which picks a piece up without looking, is refused while it holds something
// All or none: with one of them missing no piece gets storage (Kiln.Blocks' GameFurnitureRuntime), so none can hold an item the save would drop.
// After a fault the map may hold an incomplete record. No retry may publish it or run another writer over it.
#include <windows.h>

#include "furniture.h"

#include <algorithm>
#include <atomic>
#include <cstring>
#include <mutex>
#include <shared_mutex>
#include <string>
#include <string_view>
#include <unordered_set>

#include "furniture_hooks.h"
#include "game_functions/gameplay.g.h"
#include "game_functions/saves.g.h"
#include "game_functions/world.g.h"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_types.h"

namespace ksaves::furniture {
namespace {

namespace gf = kiln::gate::functions;

constexpr const char* kFeature = "saves.furniture_layout";
constexpr const char* kRow = "saves.furniture";

// The 18 bytes at saves/ChestReaderCreate: mov rcx,[r14]; mov [rsp+48h],rdx; lea rdx,[rsp+60h]; mov [rsp+40h],rax. None depends on where it stands.
// kiln-game-value: sigdb saves/ChestReaderCreate
constexpr uint8_t kWindow[] = {0x49, 0x8B, 0x0E, 0x48, 0x89, 0x54, 0x24, 0x48, 0x48, 0x8D, 0x54, 0x24, 0x60, 0x48, 0x89, 0x44, 0x24, 0x40};
constexpr uint32_t kCall = 5;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Furniture g_f;
uint32_t g_guid_at = 0;            // where the reader keeps the template's GUID on its stack
uint32_t g_empty = 0, g_empty_at = 0;  // InventoryEmptyState and its flag
uint32_t g_used = 0;
uintptr_t g_site = 0, g_create = 0, g_result = 0;
uint32_t g_full = 0;

std::mutex g_mu;                   // arming and the reason
enum class State : uint32_t { Asleep, On, Off };
std::atomic<State> g_state{State::Asleep};
std::string g_why;
std::atomic<uint64_t> g_kept{0};

struct Hooks {
    KilnHandle create = 0, result = 0;
    gf::Subscription write, pick_up;
};
Hooks& hooks() {
    static auto* h = new Hooks;
    return *h;
}

std::shared_mutex g_tracked_mu;
std::unordered_set<KilnEntity> g_tracked;

KilnStr ks(std::string_view s) { return KilnStr{s.data(), s.size()}; }

void say(int level, std::string_view text) { g_api->log(g_owner, level, ks(text)); }

void row(uint32_t state, uint32_t reason, const std::string& text) {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (caps && caps->report) caps->report(g_owner, ks(kRow), state, reason, KilnStr{text.data(), text.size()});
}

bool number(const char* name, uint32_t* out) {
    int64_t v = 0;
    if (g_api->constant(ks(name), &v) != KILN_OK || v < 0 || v > 0x7FFFFFFF) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}
template <class F>
bool function(const char* name, F* out) {
    uintptr_t at = 0;
    if (g_api->symbol(ks(name), &at) != KILN_OK || !at) return false;
    *out = reinterpret_cast<F>(at);
    return true;
}

// Empty: everything the running build needs is known. Else why not.
std::string layout() {
    if (!g_api->feature(ks(kFeature))) return "this game build's save code is another one (saves.furniture_layout)";
    auto& r = g_f.record;
    auto& p = g_f.at;
    bool ok = number("saves/chest.size", &r.size) && number("saves/chest.item", &r.used_item) && number("saves/chest.item_set", &r.used_item_set) &&
              number("saves/chest.named", &r.name_set) && number("saves/chest.name", &r.name) && number("saves/chest.template", &r.template_ref) && number("saves/chest.pages", &r.w_chain) &&
              number("saves/page.next", &r.w_page_next) && number("saves/page.stacks", &r.w_page_stacks) && number("saves/stack.size", &r.stack_size) &&
              number("saves/stack.slot", &r.stack_slot);
    r.r_pages = r.w_chain;
    ok = ok && number("saves/piece.world", &p.piece_world) && number("saves/piece.parts", &p.piece_parts) && number("saves/piece.id", &p.piece_id) &&
         number("saves/piece.turn", &p.piece_turn) && number("saves/piece.changed", &p.piece_changed) && number("saves/build.pieces", &p.pieces) &&
         number("saves/pieces.room", &p.pieces_room) && number("saves/pieces.records", &p.pieces_records) && number("saves/record.place", &p.record_place) &&
         number("saves/record.turn", &p.record_turn) && number("saves/record.block", &p.record_block) && number("saves/block.first", &p.block_first) &&
         number("saves/block.family", &p.block_family) && number("saves/record.last_family", &p.last_family) &&
         number("saves/entity.template", &p.entity_template) && number("saves/template.place", &p.template_place) &&
         number("saves/parts.inventory_setup", &p.parts_inventory) && number("saves/load.stacks", &p.load_stacks) &&
         number("saves/chest_read.template", &g_guid_at) && number("gamedata/tinfo.world_data", &p.world_templates) &&
         number("gamedata/tarr.count", &p.templates_count) && number("gamedata/tinfo.size", &p.template_size);
    ok = ok && function("saves/FindPieceRecord", &g_f.find_record) && function("saves/TakeOutRecord", &g_f.take_out) && function("saves/PartOf", &g_f.part_of) &&
         function("saves/FurnitureWriteResult", &g_result) && number("saves/chest.full", &g_full) && g_full && g_full <= UINT8_MAX &&
         function("saves/ChestReaderCreate", &g_site) && function("saves/CreatePlaced", &g_create) && gf::saves::writePiece::is_resolved() &&
         gf::gameplay::pickUpProp::is_resolved() && gf::world::getComponent::is_resolved();
    return ok ? std::string() : "a place in this game build's save code is not known";
}

// The family of chests and the flag of an empty inventory, by their names in the game's own types.
std::string types() {
    const auto* t = static_cast<const KilnTypesApi*>(g_api->service(ks(KILN_TYPES_SERVICE), 1));
    if (!t) return "kiln.types is not here";
    KilnTypeInfo info{};
    info.size = sizeof info;
    const KilnType* family = t->type_by_name(ks("keen::ecs::TemplateFamily"));
    bool found = false;
    if (family && t->type_info(family, &info) == KILN_OK)
        for (uint32_t i = 0; i < info.field_count && !found; ++i) {
            KilnStr name{};
            int64_t value = 0;
            if (t->type_enum(family, i, &name, &value) != KILN_OK || std::string_view(name.ptr, name.len) != "Container" || value <= 0 || value > 255) continue;
            g_f.record.chest_family = static_cast<uint8_t>(value);
            found = true;
        }
    if (!found) return "the game's kinds of saved things can't be read";
    const KilnType* setup = t->type_by_name(ks("keen::ecs::InventorySetup"));
    info = {};
    info.size = sizeof info;
    found = false;
    if (setup && t->type_info(setup, &info) == KILN_OK)
        for (uint32_t i = 0; i < info.field_count; ++i) {
            KilnTypeField f{};
            if (t->type_field(setup, i, &f) != KILN_OK || std::string_view(f.name.ptr, f.name.len) != "availableSlotCount") continue;
            g_f.available_at = static_cast<uint32_t>(f.offset);
            found = g_f.available_at < info.type_size;
            break;
        }
    if (!found) return "the game's available slot count can't be read";
    const KilnType* used = t->type_by_name(ks("keen::ecs::UsedItem"));
    info = {};
    info.size = sizeof info;
    if (!used || t->type_info(used, &info) != KILN_OK || info.type_size != sizeof(uint32_t)) return "the placing item can't be read";
    g_used = info.hash;
    const KilnType* empty = t->type_by_name(ks("keen::ecs::InventoryEmptyState"));
    info = {};
    info.size = sizeof info;
    if (empty && t->type_info(empty, &info) == KILN_OK)
        for (uint32_t i = 0; i < info.field_count; ++i) {
            KilnTypeField f{};
            if (t->type_field(empty, i, &f) != KILN_OK || std::string_view(f.name.ptr, f.name.len) != "isEmpty") continue;
            g_empty = info.hash;
            g_empty_at = static_cast<uint32_t>(f.offset);
            return {};
        }
    return "the game's mark of an empty inventory can't be read";
}

std::string window(const KilnHooksApi* h) {
    if (!h || h->header.size < offsetof(KilnHooksApi, code_state) + sizeof h->code_state || !h->code_state || !h->read_original ||
        !h->mid2_checked || !h->revoke) return "kiln.hooks is older than this needs";
    uint32_t code = KILN_CODE_UNKNOWN;
    uint64_t generation = 0;
    uint8_t bytes[sizeof kWindow + kCall]{};
    if (h->code_state(g_result, 19, &code, &generation) != KILN_OK || code != KILN_CODE_ORIGINAL)
        return "another program changed the game's world save result check";
    if (h->code_state(g_site, sizeof bytes, &code, &generation) != KILN_OK || code != KILN_CODE_ORIGINAL)
        return "another program changed the game's code that reads chests out of a save";
    if (h->read_original(g_site, bytes, sizeof bytes) != KILN_OK || std::memcmp(bytes, kWindow, sizeof kWindow) != 0 || bytes[sizeof kWindow] != 0xE8)
        return "the game's code that reads chests out of a save is another one";
    int32_t rel = 0;
    std::memcpy(&rel, bytes + sizeof kWindow + 1, sizeof rel);
    return g_site + sizeof bytes + static_cast<intptr_t>(rel) == g_create ? std::string() : "the game's code that reads chests out of a save calls something else";
}

// ---- the hooks ----

using Write = gf::saves::writePiece::OverrideEvent;

bool write(Write& ev, volatile bool& in_game) {
    if (!g_f.ours(ev.record)) {
        in_game = true;
        (void)ev.call_original();
        in_game = false;
        return true;
    }
    const uint8_t own = ev.family;
    const auto boxed = g_f.counts.boxed.load(std::memory_order_relaxed);
    const int status = g_f.write(ev.piece, ev.record, own, [&](uint8_t family) {
        // The piece's own writer is the rest of the chain, once at most (write_piece runs it last). The chests' goes straight to the game.
        in_game = true;
        const bool called = family == own ? ev.call_original() == KILN_OK :
            gf::saves::writePiece::call_unhooked(g_owner, ev.out, ev.piece, ev.record, family).ok();
        in_game = false;
        return called ? static_cast<int>(*static_cast<const uint8_t*>(ev.out)) : -1;
    });
    ev.set_result(ev.out);
    if (!boxed && g_f.counts.boxed.load(std::memory_order_relaxed))
        say(KILN_LOG_INFO, "saves: furniture with items in it is saved as the game's own storage boxes (the first one of this run)");
    return status == 0;
}

void broke() {
    g_f.guard.fail();
    if (g_state.exchange(State::Off, std::memory_order_acq_rel) == State::Off) return;
    constexpr const char* why = "a furniture save failed. World writes are stopped until restart";
    {
        std::lock_guard lk(g_mu);
        g_why = why;
    }
    row(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
    say(KILN_LOG_ERROR, "saves: furniture could not be saved safely. This world cannot save again in this session. Stop playing and restart now. "
                        "The last successful world file stays on disk. Please report this with the log");
}

void on_write(Write& ev) {
    if (!g_f.guard.blocked() && (!ev.piece || ev.family == g_f.record.chest_family || g_state.load(std::memory_order_acquire) != State::On)) {
        (void)ev.call_original();
        return;
    }
    if (g_f.guard.attempt([&](volatile bool& in_game) { return write(ev, in_game); })) return;
    store<uint64_t>(static_cast<uint8_t*>(ev.out), 0, g_full);
    ev.set_result(ev.out);
    broke();
}

// RAX is the serializer's result buffer. The next instructions release the snapshot before
// testing its status. Leave cleanup, retry handling and reporting to the game on both paths.
void KILN_CALL on_result(KilnRegisters* r, void*) {
    if (r) g_f.guard.finish(reinterpret_cast<uint8_t*>(r->rax), static_cast<uint8_t>(g_full));
}

void KILN_CALL on_create(KilnRegisters* r, void*) {
    if (!r || g_state.load(std::memory_order_acquire) != State::On) return;
    thread_local NewParts parts;
    const auto* list = reinterpret_cast<const Part*>(r->rax);
    uint64_t count = r->rdx;
    const bool first = !g_f.counts.returned.load(std::memory_order_relaxed);
    if (!g_f.bring_back(reinterpret_cast<uint8_t*>(r->rbx), reinterpret_cast<const uint8_t*>(r->r14), reinterpret_cast<uint8_t*>(r->rsp) + g_guid_at, list, count, parts))
        return;
    r->rax = reinterpret_cast<uintptr_t>(list);
    r->rdx = count;
    if (first) say(KILN_LOG_INFO, "saves: a storage box of this world is the piece of furniture again that held its items (the first one of this run)");
}

void on_pick_up(gf::gameplay::pickUpProp::BeforeEvent& ev) {
    if (!ev.what) return;
    const KilnEntity piece = *static_cast<const KilnEntity*>(ev.what);
    bool tracked;
    {
        std::shared_lock lk(g_tracked_mu);
        tracked = g_tracked.count(piece) != 0;
    }
    const uintptr_t world = g_api->world(KILN_WORLD_SERVER);
    struct {
        const uint8_t* bytes = nullptr;
        uint64_t size = 0;
    } state;
    std::optional<bool> empty;
    uint32_t item = 0;
    if (world) {
        auto* w = reinterpret_cast<void*>(world);
        if (gf::world::getComponent::call(g_owner, &state, w, g_empty, piece).ok() && state.bytes && state.size > g_empty_at)
            empty = state.bytes[g_empty_at] != 0;
        if (!tracked && empty == false && gf::world::getComponent::call(g_owner, &state, w, g_used, piece).ok() && state.bytes && state.size >= sizeof item)
            item = load<uint32_t>(state.bytes, 0);
    }
    if (!g_f.protect(tracked, item, empty)) return;
    g_kept.fetch_add(1, std::memory_order_relaxed);
    ev.cancel(0);
}

void faulted(KilnHandle) {
    broke();
}

std::string arm() {
    if (auto why = layout(); !why.empty()) return why;
    if (auto why = types(); !why.empty()) return why;
    const KilnHooksApi* h = kiln::hooks_v2(g_api);
    if (auto why = window(h); !why.empty()) return why;
    auto& hk = hooks();
    // Rules are published only after all four installations succeed. Roll back partial installs
    // even if a subscription throws, before any piece can be changed.
    struct Rollback {
        const KilnHooksApi* api;
        Hooks& installed;
        bool done = false;
        ~Rollback() {
            if (done) return;
            installed.write.reset();
            installed.pick_up.reset();
            if (installed.create) api->revoke(installed.create);
            if (installed.result) api->revoke(installed.result);
            installed.create = installed.result = 0;
        }
    } rollback{h, hk};
    KilnHookOrder result_order{};
    result_order.size = sizeof result_order;
    result_order.label = ks("saves/FurnitureWriteResult");
    uint32_t missed = 0;
    if (h->mid2_checked(g_owner, g_result, &result_order, &on_result, nullptr, &hk.result, &missed) != KILN_OK || !hk.result)
        return "the game's world save result cannot be checked";
    if (!hk.create) {
        KilnHookOrder order{};
        order.size = sizeof order;
        order.label = ks("saves/ChestReaderCreate");
        uint32_t unchecked = 0;
        if (const auto rc = h->mid2_checked(g_owner, g_site, &order, &on_create, nullptr, &hk.create, &unchecked); rc != KILN_OK || !hk.create) {
            hk.create = 0;
            return "the hook in the game's chest reader can't be put in (kiln error " + std::to_string(rc) + ")";
        }
    }
    if (!hk.pick_up.ok()) hk.pick_up = gf::gameplay::pickUpProp::before(g_owner, &on_pick_up, 0, 0, "saves/FurniturePickUp", &faulted);
    if (!hk.pick_up.ok()) return "the hook on the game's undo can't be put in";
    if (!hk.write.ok()) hk.write = gf::saves::writePiece::override_fn(g_owner, &on_write, 0, 0, "saves/FurnitureWrite", &faulted);
    if (!hk.write.ok()) return "the hook on the game's save can't be put in";
    rollback.done = true;
    return {};
}

// ---- the table ----

KilnResult KILN_CALL t_set(const KilnSavesFurniturePiece* pieces, uint32_t piece_count, const KilnSavesFurnitureBox* boxes, uint32_t box_count) {
    if ((piece_count && !pieces) || (box_count && !boxes) || piece_count > 65536 || box_count > Furniture::kMaxBoxes) return KILN_ERR_INVALID_ARGUMENT;
    try {
        std::vector<Rule> rules;
        rules.reserve(piece_count);
        for (uint32_t i = 0; i < piece_count; ++i) {
            const auto& p = pieces[i];
            if (!p.item || !p.parts || !p.part_count || p.part_count > NewParts::kRoom / 2 || p.slots < kPageSlots || p.slots > kMaxPages * kPageSlots || p.slots % kPageSlots)
                return KILN_ERR_INVALID_ARGUMENT;
            Rule r;
            r.piece.item = p.item;
            std::memcpy(r.piece.guid.data(), p.template_guid, sizeof p.template_guid);
            r.piece.slots = static_cast<uint8_t>(p.slots);
            r.piece.title = p.title;
            r.setup = p.setup;
            r.slots_at = p.slots_at;
            r.state = p.state;
            r.empty_at = p.empty_at;
            for (uint32_t k = 0; k < p.part_count; ++k) {
                const auto& part = p.parts[k];
                if (!part.kind || !part.bytes || !part.size || part.size > 4096) return KILN_ERR_INVALID_ARGUMENT;
                const auto* b = static_cast<const uint8_t*>(part.bytes);
                r.parts.push_back({part.kind, {b, b + part.size}});
            }
            if (!r.sound()) return KILN_ERR_INVALID_ARGUMENT;
            rules.push_back(std::move(r));
        }
        std::vector<Box> with;
        for (uint32_t i = 0; i < box_count; ++i) {
            if (!boxes[i].slots || boxes[i].slots > kMaxPages * kPageSlots) return KILN_ERR_INVALID_ARGUMENT;
            Box b;
            std::memcpy(b.guid.data(), boxes[i].template_guid, sizeof boxes[i].template_guid);
            b.slots = static_cast<uint8_t>(boxes[i].slots);
            with.push_back(b);
        }
        std::lock_guard lk(g_mu);
        if (g_state.load(std::memory_order_acquire) == State::Asleep && piece_count) {
            const Rules* now = g_f.rules();
            if (with.empty() && (!now || now->boxes.empty())) return KILN_ERR_INVALID_ARGUMENT;
            g_why = arm();
            g_state.store(g_why.empty() ? State::On : State::Off, std::memory_order_release);
            if (g_why.empty()) {
                say(KILN_LOG_INFO, "saves: furniture that holds items is saved with them from now on (" + std::to_string(piece_count) + " kinds)");
            } else {
                say(KILN_LOG_WARN, "saves: furniture the game has can't hold items here: " + g_why);
                row(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, g_why);
            }
        }
        if (g_state.load(std::memory_order_acquire) == State::Off) return KILN_ERR_UNAVAILABLE;
        for (const Rule& r : rules)
            if (g_f.available_at >= r.parts[r.setup].bytes.size()) return KILN_ERR_INVALID_ARGUMENT;
        bool accepted = false;
        g_f.set(std::move(rules), std::move(with), &accepted);
        return accepted ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL t_track(KilnEntity entity, uint32_t on) {
    if (!entity) return KILN_ERR_INVALID_ARGUMENT;
    try {
        std::unique_lock lk(g_tracked_mu);
        if (on && (g_state.load(std::memory_order_acquire) != State::On || g_f.guard.blocked() ||
                   !g_f.can_store(reinterpret_cast<const uint8_t*>(g_api->world(KILN_WORLD_SERVER))))) return KILN_ERR_UNAVAILABLE;
        if (on) g_tracked.insert(entity);
        else g_tracked.erase(entity);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL t_status(KilnSavesFurnitureStatus* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    const auto n = [](const std::atomic<uint64_t>& v) { return v.load(std::memory_order_relaxed); };
    *out = {sizeof *out, static_cast<uint32_t>(g_state.load(std::memory_order_acquire)), n(g_f.counts.boxed), n(g_f.counts.returned), n(g_f.counts.stayed), n(g_f.counts.refused), n(g_kept)};
    return KILN_OK;
}

size_t KILN_CALL t_why(char* out, size_t cap) {
    std::lock_guard lk(g_mu);
    if (out && cap) std::memcpy(out, g_why.data(), std::min(cap, g_why.size()));
    return g_why.size();
}

const KilnSavesFurnitureInternalApi kTable = {{sizeof(KilnSavesFurnitureInternalApi), KILN_SAVES_FURNITURE_INTERNAL_VERSION}, sizeof(KilnSavesFurnitureInternalApi), 0,
                                              &t_set, &t_track, &t_status, &t_why};

}  // namespace

void new_world() {
    // Only a new world has a fresh record map. Never clear the guard on a stop or a mod reload.
    std::unique_lock lk(g_tracked_mu);
    g_tracked.clear();
    g_f.guard.new_world();
}

const KilnSavesFurnitureInternalApi* start(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    KilnBuildInfo build{};
    build.size = sizeof build;
    std::string why = api->build_info(&build) != KILN_OK || !build.hooks_enabled ? "Kiln's hooks are off" : layout();
    {
        std::lock_guard lk(g_mu);
        g_why = why;
    }
    if (why.empty()) {
        row(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "furniture the game has can hold items: a filled piece is saved as one of the game's own storage boxes");
    } else {
        g_state.store(State::Off, std::memory_order_release);
        row(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, why);
    }
    return &kTable;
}

}  // namespace ksaves::furniture
