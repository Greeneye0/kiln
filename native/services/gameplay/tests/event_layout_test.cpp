// SPDX-License-Identifier: MIT
// Production event emitter over fixture buffers, never a game process.
#include <cmath>
#include "../program.cpp"
#include "../intercept.cpp"
#include <cassert>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <map>
#include <string>
#include "fake_types.h"
#include "nlohmann/json.hpp"
#include "../event_layout.h"
namespace kg {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
Fns fn;
Features F;
EventIds H;
uint64_t g_step = 1;
KilnGameplayEvent received{};
int dispatches = 0;
bool cancel = true;
void logf(int, const char*, ...) {}
bool has_subscribers(uint32_t) { return true; }
bool zones_any(uint32_t) { return false; }
bool objects_any(uint32_t) { return false; }
uint32_t object_check_host(KilnEntity, KilnEntity, uint32_t) { return 0; }
uint32_t zone_check(KilnEntity, double, double, double, uint32_t, uint32_t) { return 0; }
void gate_zone_denied(uint32_t) {}
bool entity_position(KilnEntity, KilnVec3* out) { *out = {}; return true; }
uint32_t kind_of(KilnEntity) { return 0; }
bool dispatch(KilnGameplayEvent* event) { received = *event; ++dispatches; return cancel; }
}
using namespace kg;
namespace {
int emits = 0;
uint8_t bytes[128] = {};
}
// A struct's base class, as the dump's "inner" names it (fake_types answers no inner; kiln.types does).
std::map<std::string, std::string> bases;
KilnResult KILN_CALL based_type_info(const KilnType* type, KilnTypeInfo* out) {
    const auto rc = fake_types::type_info(type, out);
    if (rc == KILN_OK)
        if (const auto it = bases.find(std::string(out->qualified_name.ptr, out->qualified_name.len)); it != bases.end())
            out->inner = fake_types::handle(fake_types::current->find(it->second));
    return rc;
}
void load(const std::filesystem::path& path, fake_types::Catalog& c) {
    std::ifstream f(path); const auto d = nlohmann::json::parse(f);
    bases.clear();
    for (const auto& t : d["types"]) {
        uint8_t kind = t.value("kind", 0); const uint32_t size = t.value("size", 0u);
        if (kind == KILN_TYPE_TYPEDEF) kind = size == 1 ? KILN_TYPE_U8 : size == 2 ? KILN_TYPE_U16 : size == 4 ? KILN_TYPE_U32 : KILN_TYPE_U64;
        std::vector<fake_types::Field> fields;
        if (kind == KILN_TYPE_STRUCT && t.contains("fields"))
            for (const auto& field : t["fields"]) fields.push_back({field.value("name", ""), field.value("type", ""), field.value("offset", 0ull)});
        const auto name = t.value("qualifiedName", "");
        c.add(name, size, kind, 0, std::move(fields));
        if (kind == KILN_TYPE_STRUCT && t.contains("inner") && t["inner"].is_string()) bases[name] = t["inner"];
    }
}
int main(int argc, char** argv) {
    assert(argc == 2);
    H.craft_request = 1; H.accept_offer = 2; H.loot = 3; H.pickup = 4; H.accepted = 5; H.declined = 6;
    g_slot_craft = 0;
    KilnGateFunctionsApi gf_api{};
    gf_api.header = {sizeof gf_api, KILN_GATE_FUNCTIONS_VERSION};
    gf_api.call = [](KilnOwner, uint32_t id, KilnCallFrame* f) -> KilnResult {
        namespace gf = kiln::gate::functions;
        if (id == gf::gameplay::jobEventBuffer::kStableId) { gf::detail::write_ret<void*>(f, bytes); return KILN_OK; }
        if (id == gf::gameplay::jobProgramId::kStableId) { gf::detail::write_ret<uint16_t>(f, 1u); return KILN_OK; }
        if (id == gf::gameplay::emitEvent::kStableId) { ++emits; gf::detail::write_ret<void*>(f, bytes); return KILN_OK; }
        return KILN_ERR_UNAVAILABLE;
    };
    kiln::gate::functions::bind(&gf_api);
    uint64_t iter[] = {1};
    KilnGameplayInject r{}; r.kind = KILN_GAMEPLAY_INJECT_CRAFT; r.actor = 7; r.target = 9; r.id = 42; r.amount = 3;
    emit_one(nullptr, iter, r);
    assert(emits == 0);  // missing reflected craft fields must refuse before the emitter or any payload write
    int builds = 0;
    for (const char* side : {"client", "server"})
        for (const auto& path : std::filesystem::directory_iterator(std::filesystem::path(argv[1]) / "sigdb/types" / side)) {
            if (path.path().stem() == "c5c9fe50c6398d2adedd98923c2d04bf9d9b4af64c1447ac167cdf8f874ff84f") continue;
            fake_types::Catalog c; load(path.path(), c); auto api = fake_types::api(&c); api.type_info = &based_type_info;
            events::current = events::resolve(&api); const auto l = events::current;
            assert(l.craft.emit_ok() && l.craft.size == 0x38 && l.craft.actor == 8 && l.craft.target == 12 && l.craft.id == 16 && l.craft.amount == 20 && l.craft.time == 0);
            assert(l.accept.emit_ok() && l.accept.size == 24 && l.accept.actor == 8 && l.accept.target == 12 && l.accept.id == 16);
            assert(l.loot.emit_ok() && l.loot.size == 128 && l.loot.actor == 8 && l.loot.target == 12 && l.loot.id == 16 && l.loot.all == 20 && l.loot.bypass == 120);
            assert(l.pickup.ok() && l.pickup.size == 48 && l.pickup.position == 8 && l.pickup.id == 20 && l.pickup.amount == 24 && l.pickup.actor == 28 && l.pickup.target == 32 && l.pickup.extra == 36 && l.pickup.slot == 40 && l.pickup.hide == 44);
            assert(l.accepted.ok() && l.accepted.size == 24 && l.accepted.actor == 8 && l.accepted.target == 12 && l.accepted.id == 16);
            assert(l.declined.ok() && l.declined.size == 12 && l.declined.actor == 0 && l.declined.target == 4 && l.declined.id == 8);
            emits = 0; emit_one(nullptr, iter, r); assert(emits == 1);
            uint32_t actor = 0, target = 0, recipe = 0; uint16_t amount = 0;
            std::memcpy(&actor, bytes + 8, 4); std::memcpy(&target, bytes + 12, 4); std::memcpy(&recipe, bytes + 16, 4); std::memcpy(&amount, bytes + 20, 2);
            assert(actor == 7 && target == 9 && recipe == 42 && amount == 3);
            std::vector<uint8_t> record(8 + sizeof bytes); std::memcpy(record.data() + 8, bytes, sizeof bytes);
            cancel = true; dispatches = 0; on_record(record.data(), H.craft_request, l.craft.size);
            assert(dispatches == 1 && received.actor == 7 && received.target == 9 && received.id == 42 && received.amount == 3 && rd32(record.data() + 8 + 12) == 0);
            auto* craft = c.find("keen::ecs::CraftRecipeEvent");
            std::erase_if(craft->fields, [](const auto& f) { return f.name == "recipeAmount"; }); craft->count = craft->fields.size();
            const auto missing = events::resolve(&api);
            assert(!missing.craft.ok() && missing.accept.emit_ok() && missing.loot.emit_ok() && missing.pickup.ok() && missing.accepted.ok() && missing.declined.ok());
            events::current = missing; emits = 0; emit_one(nullptr, iter, r); assert(emits == 0);
            std::memcpy(record.data() + 8, bytes, sizeof bytes); const auto untouched = record;
            dispatches = 0; on_record(record.data(), H.craft_request, l.craft.size);
            assert(dispatches == 0 && record == untouched);
            for (auto hash : {H.accept_offer, H.loot}) {
                std::memcpy(record.data() + 8, bytes, sizeof bytes); dispatches = 0;
                on_record(record.data(), hash, hash == H.loot ? l.loot.size : l.accept.size);
                assert(dispatches == 1 && rd32(record.data()) == H.declined && rd32(record.data() + 8) == 7 && rd32(record.data() + 12) == 9 && rd32(record.data() + 16) == 42);
            }
            events::current = l;
            cancel = false; dispatches = 0;
            std::memcpy(record.data() + 8, bytes, sizeof bytes); on_record(record.data(), H.accepted, l.accepted.size);
            assert(dispatches == 1 && received.op == 1 && received.actor == 7 && received.target == 9 && received.id == 42);
            wr32(record.data() + 8, 7); wr32(record.data() + 12, 9); wr32(record.data() + 16, 42);
            on_record(record.data(), H.declined, l.declined.size);
            assert(dispatches == 2 && received.op == 0 && received.actor == 7 && received.target == 9 && received.id == 42);
            const float pos[3] = {1, 2, 3}; std::memcpy(record.data() + 16, pos, sizeof pos);
            wr32(record.data() + 28, 42); wr32(record.data() + 32, 2); wr32(record.data() + 36, 7);
            wr32(record.data() + 40, 9); wr32(record.data() + 44, 111); record[48] = 3; record[52] = 1;
            on_record(record.data(), H.pickup, l.pickup.size);
            assert(dispatches == 3 && received.kind == KILN_GAMEPLAY_PICKUP && received.position.x == 1 && received.position.y == 2 &&
                   received.position.z == 3 && received.id == 42 && received.amount == 2 && received.actor == 7 && received.target == 9 &&
                   received.extra == 111 && received.id2 == 3 && received.op == 1);
            // An event that no longer derives from GameEvent: GameEvent's timestamp offset is not its own, so no injection
            // of it (observation and cancellation stay), and the other kinds keep theirs.
            // (craft lost recipeAmount above, so the interaction request carries this case.)
            const auto accept_base = bases["keen::ecs::AcceptOfferedInteractionEvent"];
            bases["keen::ecs::AcceptOfferedInteractionEvent"] = "keen::ecs::Event";
            const auto no_base = events::resolve(&api);
            assert(no_base.accept.ok() && !no_base.accept.emit_ok() && no_base.accept.time < 0 && no_base.loot.emit_ok() &&
                   no_base.pickup.ok() && no_base.accepted.ok() && no_base.declined.ok());
            KilnGameplayInject offer{}; offer.kind = KILN_GAMEPLAY_INJECT_INTERACT; offer.actor = 7; offer.target = 9; offer.id = 42;
            g_slot_accept = 0;
            events::current = l; emits = 0; emit_one(nullptr, iter, offer); assert(emits == 1);  // the slot is live
            events::current = no_base; emits = 0; emit_one(nullptr, iter, offer); assert(emits == 0);
            std::memcpy(record.data() + 8, bytes, sizeof bytes); dispatches = 0; cancel = true;  // observation and cancel stay
            on_record(record.data(), H.accept_offer, no_base.accept.size);
            assert(dispatches == 1 && rd32(record.data()) == H.declined);
            cancel = false; g_slot_accept = -1;
            bases["keen::ecs::AcceptOfferedInteractionEvent"] = accept_base; events::current = l;
            auto* game_event = c.find("keen::ecs::GameEvent"); game_event->fields.clear(); game_event->count = 0;
            const auto no_time = events::resolve(&api);
            assert(no_time.accept.ok() && !no_time.accept.emit_ok() && no_time.loot.ok() && !no_time.loot.emit_ok() && no_time.pickup.ok());
            std::printf("PASS %s: all six event layouts equal historical literals; lost craft/time fields have narrow scope\n", path.path().stem().c_str());
            ++builds;
        }
    assert(builds == 11);  // every type dump except c5c9fe50, including client 27410447 and server 27410843
    std::puts("event layout: every check passed across eleven reflected builds (base-class timestamp included)");
}
