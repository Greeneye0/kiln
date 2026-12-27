// SPDX-License-Identifier: MIT
// Exercise the published production table with every game feature unavailable. No game memory or files are accessed.
#include <windows.h>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include "kiln_api.h"
#include "services/kiln_items.h"

const KilnItemsApi* items = nullptr;
KilnResult KILN_CALL publish(KilnOwner, KilnStr name, const void* table) {
    if (name.len == std::strlen(KILN_ITEMS_SERVICE) && !std::memcmp(name.ptr, KILN_ITEMS_SERVICE, name.len))
        items = static_cast<const KilnItemsApi*>(table);
    return KILN_OK;
}
int main(int argc, char** argv) {
    if (argc != 2) return 2;
    HMODULE module = LoadLibraryA(argv[1]);
    if (!module) { std::printf("FAIL load kiln-items: %lu\n", GetLastError()); return 1; }
    auto main = reinterpret_cast<KilnResult(KILN_CALL*)(const KilnApi*, KilnOwner, KilnPluginInfo*)>(GetProcAddress(module, "kiln_plugin_main"));
    if (!main) return 1;
    KilnApi api{};
    api.size = sizeof api;
    api.abi_version = KILN_ABI_VERSION;
    api.version = +[]() -> KilnStr { return {"test", 4}; };
    api.log = +[](KilnOwner, int32_t, KilnStr) {};
    api.feature = +[](KilnStr) { return false; };
    api.path = +[](int32_t, char*, size_t, size_t*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    api.symbol = +[](KilnStr, uintptr_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    api.constant = +[](KilnStr, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    api.service = +[](KilnStr, uint32_t) -> const void* { return nullptr; };
    api.register_service = &publish;
    api.subscribe_tick = +[](KilnOwner, int32_t, KilnTickFn, void*, KilnHandle*) -> KilnResult { return KILN_OK; };
    api.subscribe_world_tick = +[](KilnOwner, uint32_t, int32_t, KilnTickFn, void*, KilnHandle*) -> KilnResult { return KILN_OK; };
    api.subscribe_world = +[](KilnOwner, KilnWorldEventFn, void*, KilnHandle*) -> KilnResult { return KILN_OK; };
    api.on_tick_thread = +[] { return true; };
    api.server_world = +[]() -> uintptr_t { return 0; };
    api.side = +[]() -> uint32_t { return KILN_SIDE_SERVER; };
    KilnPluginInfo info{};
    if (main(&api, 1, &info) != KILN_OK || !items) return 1;
    int checks = 0, failed = 0;
    auto check = [&](bool ok, const char* text) { ++checks; if (!ok) { ++failed; std::printf("FAIL %s\n", text); } };
    // v9 is append-only: read_marked, then the perk slots pair, then the item configs pair, then loot (kiln_items.h).
    static_assert(offsetof(KilnItemsApi, read_marked) == 400 && offsetof(KilnItemsApi, perk_slots_read) == 408 &&
                  offsetof(KilnItemsApi, perk_slots_write) == 416 && offsetof(KilnItemsApi, item_configs_read) == 424 &&
                  offsetof(KilnItemsApi, item_configs_write) == 432 && offsetof(KilnItemsApi, loot_status) == 440 &&
                  sizeof(KilnItemsApi) == 576);
    check(items->header.version == 9 && items->header.size == sizeof(KilnItemsApi) && items->read_marked,
          "the production table preserves v9 and read_marked at 400");
    check(items->item_configs_read && items->item_configs_write &&
          items->item_configs_write(1, nullptr) == KILN_ERR_UNAVAILABLE,
          "item configs are appended but unavailable on an unverified host");
    check(items->perk_slots_read && items->perk_slots_write && items->perk_slots_write(1, nullptr) == KILN_ERR_UNAVAILABLE,
          "perk slots are appended but unavailable on an unverified host");
    KilnItemsPerkSlots slots{sizeof(KilnItemsPerkSlots), 42, 7, 88, 1, {99}};
    check(items->perk_slots_read && items->perk_slots_read(42, 7, &slots) == KILN_ERR_UNAVAILABLE &&
          slots.mask == 1 && slots.ids[0] == 99, "unsupported reads leave the caller's buffer unchanged");
    check(items->perk_slots_write && items->perk_slots_write(1, &slots) == KILN_ERR_UNAVAILABLE,
          "a write cannot bypass an unavailable perk probe");
    --slots.size;
    check(items->perk_slots_read && items->perk_slots_write &&
          items->perk_slots_read(42, 7, &slots) == KILN_ERR_INVALID_ARGUMENT &&
          items->perk_slots_write(1, &slots) == KILN_ERR_INVALID_ARGUMENT,
          "both perk slots calls reject truncated buffers before touching the world");
    KilnItemsUnmovedTakeRequest q{};
    q.checked.base = {sizeof q, KILN_ITEMS_EXACT_SLOT, 3, 5, 1};
    q.checked.base.slot = KILN_SLOT_ID(3, 1);
    q.checked.base.pide = 7001;
    q.mark = 99;
    check(items->take(1, &q.checked.base, nullptr, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "a plain take must refuse a nonzero mark without TAKE_UNMOVED");
    q.checked.base.flags |= KILN_ITEMS_TAKE_CHECKED;
    check(items->take(1, &q.checked.base, nullptr, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "a checked take must refuse a nonzero mark without TAKE_UNMOVED");
    q.checked.base.flags |= KILN_ITEMS_TAKE_UNMOVED;
    check(items->take(1, &q.checked.base, nullptr, nullptr, nullptr) == KILN_ERR_UNAVAILABLE,
          "a valid marked take is unavailable with the history off");
    q.checked.base.flags &= ~KILN_ITEMS_TAKE_CHECKED;
    check(items->take(1, &q.checked.base, nullptr, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "TAKE_UNMOVED requires TAKE_CHECKED");
    uint32_t count = 12;
    check(items->read_marked(3, nullptr, nullptr, nullptr, 1, &count) == KILN_ERR_INVALID_ARGUMENT && count == 0,
          "a marked read refuses a missing marks buffer and resets the count");
    check(items->read_marked(3, nullptr, nullptr, nullptr, 0, &count) == KILN_ERR_UNAVAILABLE,
          "a count-only marked read is unavailable, not a null-buffer fault, with reads off");
    std::printf("unmoved ABI: %d checks, %d failed\n", checks, failed);
    // The service keeps callbacks and function tables until process exit, just as in the loader.
    return failed ? 1 : 0;
}
