// SPDX-License-Identifier: MIT
// Exercise the real queue and ownership code without a game or Windows hooks.
#include "../program.cpp"
#include <cstdio>
namespace kg {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
Fns fn;
Features F;
EventIds H;
void logf(int, const char*, ...) {}
}
using namespace kg;
namespace {
bool present = false;
uint32_t fail_part = 0, last_part = 0;
KilnResult queue_result = KILN_OK;
int failures = 0, checks = 0;
void check(bool ok, const char* message) {
    ++checks;
    if (!ok) { ++failures; std::fprintf(stderr, "FAIL %s\n", message); }
}
void apply() { each(nullptr, nullptr, 0, nullptr); }
void reset() { program_world_reset(); present = false; queue_result = KILN_OK; }
}
int main() {
    KilnWorldApi world{};
    world.program_info = [](KilnHandle, KilnProgramInfo* out) -> KilnResult { out->state = KILN_PROGRAM_ACTIVE; return KILN_OK; };
    world.exists = [](KilnEntity) { return true; };
    world.component = [](KilnEntity, uint32_t, uint32_t* size) -> const void* {
        *size = present ? 56 : 0; return present ? &present : nullptr;
    };
    world.queue_add = [](KilnProgramCtx*, KilnEntity, uint32_t part, const void*, uint32_t) -> KilnResult {
        last_part = part;
        if (fail_part == part) return KILN_ERR_BUFFER_TOO_SMALL;
        if (queue_result == KILN_OK) present = true;
        return queue_result;
    };
    world.queue_remove = [](KilnProgramCtx*, KilnEntity, uint32_t) -> KilnResult {
        if (queue_result == KILN_OK) present = false;
        return queue_result;
    };
    g_world_api = &world; g_active = true;
    const uint32_t hash = kOfferComponents[0];
    uint8_t data[56]{};
    auto add = [&](KilnOwner owner) { return component_change(owner, 42, hash, data, sizeof data, KILN_GAMEPLAY_COMPONENT_ADD); };
    auto remove = [&](KilnOwner owner) { return component_change(owner, 42, hash, nullptr, 0, KILN_GAMEPLAY_COMPONENT_REMOVE); };
    check(add(10) == KILN_OK, "first owner queues an absent component");
    check(add(20) == KILN_ERR_INVALID_ARGUMENT, "pending add cannot be claimed by a second owner");
    check(remove(20) == KILN_ERR_NOT_FOUND, "pending ownership rejects another owner's removal");
    check(remove(10) == KILN_ERR_BUFFER_TOO_SMALL, "remove waits for its pending add");
    apply();
    check(present && remove(20) == KILN_ERR_NOT_FOUND, "second owner cannot remove the first owner's component");
    check(remove(10) == KILN_OK, "first owner retains removal rights after dispatch");
    apply();
    check(!present, "the rightful removal is applied");
    reset();
    check(add(10) == KILN_OK, "queue add before simulated command-buffer failure");
    queue_result = KILN_ERR_BUFFER_TOO_SMALL; apply();
    present = true; // an unrelated game component appeared after the failed add
    check(remove(10) == KILN_ERR_NOT_FOUND, "failed add confers no right to remove a later game component");
    reset();
    check(add(10) == KILN_OK, "queue a fresh component"); apply();
    check(remove(10) == KILN_OK, "queue its removal");
    queue_result = KILN_ERR_BUFFER_TOO_SMALL; apply();
    queue_result = KILN_OK;
    check(present && remove(10) == KILN_OK, "failed removal retains ownership for retry"); apply();
    check(!present, "retried removal succeeds");
    reset();
    // kiln.types present: the payload must match the component's reflected size (InteractionOfferRuntime = 56 here)
    static KilnTypesApi types{};
    types.header.size = sizeof types;
    types.header.version = KILN_TYPES_VERSION;
    types.type_by_hash = [](uint32_t h) -> const KilnType* {
        return h == kOfferComponents[0] ? reinterpret_cast<const KilnType*>(&types) : nullptr;
    };
    types.type_info = [](const KilnType*, KilnTypeInfo* out) -> KilnResult { out->type_size = 56; return KILN_OK; };
    static KilnApi api{};
    api.service = [](KilnStr name, uint32_t) -> const void* {
        return std::string_view(name.ptr, name.len) == KILN_TYPES_SERVICE ? &types : nullptr;
    };
    g_api = &api;
    check(component_change(10, 42, hash, data, 55, KILN_GAMEPLAY_COMPONENT_ADD) == KILN_ERR_INVALID_ARGUMENT,
          "a payload shorter than the reflected size is refused");
    uint8_t big[96]{};
    check(component_change(10, 42, hash, big, sizeof big, KILN_GAMEPLAY_COMPONENT_ADD) == KILN_ERR_INVALID_ARGUMENT,
          "a payload longer than the reflected size is refused");
    check(add(10) == KILN_OK, "a payload of the reflected size is queued");
    apply();
    check(present, "the matching payload is applied");
    reset();
    check(component_change(10, 42, kOfferComponents[1], big, 12, KILN_GAMEPLAY_COMPONENT_ADD) == KILN_OK,
          "a type kiln.types does not list falls back to the 1..256 bound");
    reset();
    // a seat on a piece of the game's furniture: the guest's place is allowed too, nothing else is
    check(component_change(10, 42, 0xB5E29B48u, big, 48, KILN_GAMEPLAY_COMPONENT_ADD) == KILN_ERR_INVALID_ARGUMENT, "a mod cannot add a seat through the offer queue");
    reset();
    check(component_change(0, 42, 0xC24DF82Au, big, 1, KILN_GAMEPLAY_COMPONENT_ADD) != KILN_OK, "unknown inventory layout never uses the short buffer");
    reset();
    types.type_by_hash = [](uint32_t h) -> const KilnType* { return reinterpret_cast<const KilnType*>(static_cast<uintptr_t>(h)); };
    types.type_info = [](const KilnType* type, KilnTypeInfo* out) -> KilnResult {
        const auto kind = reinterpret_cast<uintptr_t>(type);
        out->type_size = kind == 0xB5E29B48u ? 48 : kind == 0xC24DF82Au ? 84 : kind == 0xB4AD5EC0u ? 1 : kind == 0x37C4CFE7u ? 2 : 56;
        return KILN_OK;
    };
    check(component_change(0, 42, 0xB5E29B48u, big, 48, KILN_GAMEPLAY_COMPONENT_ADD) == KILN_OK, "a guest's place is queued");
    check(component_change(10, 43, 0xB19528A9u, big, 64, KILN_GAMEPLAY_COMPONENT_ADD) == KILN_ERR_INVALID_ARGUMENT,
          "an inventory's page is not a component this call changes");
    reset();
    // storage in one: its three parts go on and never come off, or the pages would be left behind
    for (const auto& [part, size] : {std::pair{0xC24DF82Au, 84u}, std::pair{0xB4AD5EC0u, 1u}, std::pair{0x37C4CFE7u, 2u}}) {
        present = false;
        check(component_change(10, 42, part, big, size, KILN_GAMEPLAY_COMPONENT_ADD) == KILN_ERR_INVALID_ARGUMENT, "another caller cannot add an inventory");
        check(component_change(0, 42, part, big, size, KILN_GAMEPLAY_COMPONENT_ADD) == KILN_OK, "a part of an inventory is queued");
        apply();
        check(component_change(0, 42, part, nullptr, 0, KILN_GAMEPLAY_COMPONENT_REMOVE) == KILN_ERR_INVALID_ARGUMENT, "and stays, also for who put it there");
        check(g_owned.empty(), "a permanent component needs no removal right");
    }
    reset();
    // more pieces than the 4,096 records it had until 1.0 (a prompt takes three)
    for (uint32_t e = 1; e <= 5000; ++e) {
        if (component_change(10, e, hash, data, sizeof data, KILN_GAMEPLAY_COMPONENT_ADD) != KILN_OK) {
            check(false, "5000 pieces have room");
            break;
        }
        present = false;
        apply();
        present = false;  // the next piece has none yet
    }
    check(g_owned.size() == 5000, "every piece's component is on record");
    reset();
    for (uint64_t e = 1; e <= 65536; ++e) g_owned[(e << 32) | hash] = {10, false};
    world.component = [](KilnEntity e, uint32_t, uint32_t*) -> const void* { return e <= 65536 ? &present : nullptr; };
    check(component_change(10, 65537, hash, data, sizeof data, KILN_GAMEPLAY_COMPONENT_ADD) == KILN_OK,
          "a full table of live offers leaves room for another piece");
    reset();
    for (const auto failed : {0x37C4CFE7u, 0xB4AD5EC0u}) {
        fail_part = failed;
        for (const auto& [part, size] : {std::pair{0x37C4CFE7u, 2u}, std::pair{0xB4AD5EC0u, 1u}, std::pair{0xC24DF82Au, 84u}})
            check(component_change(0, 65537, part, big, size, KILN_GAMEPLAY_COMPONENT_ADD) == KILN_OK, "queued next part");
        apply();
        check(last_part == failed && g_owned.empty(), "a failed prerequisite prevents setup and releases the pending changes");
        reset();
    }
    std::printf("gameplay component ownership: %s %d checks, %d failures\n", failures ? "FAIL" : "PASS", checks, failures);
    return failures ? 1 : 0;
}
