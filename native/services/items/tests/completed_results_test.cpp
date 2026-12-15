// SPDX-License-Identifier: MIT
#include "../completed_results.h"
#include "../../../core/abi/services/kiln_items.h"
#include <cstdio>
#include <cstring>

namespace {
int failures = 0;
void check(bool ok, const char* what) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", what); failures += !ok; }
KilnItemsResult result(uint64_t ticket, uint32_t count = 2) {
    KilnItemsResult r{};
    r.size = sizeof r; r.ticket = ticket; r.entity = 42; r.item = 24; r.requested = r.done = count;
    r.change_count = 1; r.changes[0].slot = 7; r.changes[0].amount = count;
    std::strcpy(r.message, "committed");
    return r;
}
}
int main() {
    static_assert(KILN_ITEMS_VERSION == 9 && offsetof(KilnItemsApi, peek_result) == 192 &&
                      offsetof(KilnItemsApi, read_instances) == 200 && offsetof(KilnItemsApi, equip) == 224 &&
                      offsetof(KilnItemsApi, set_capture) == 240 && offsetof(KilnItemsApi, socket_roll) == 288 &&
                      offsetof(KilnItemsApi, gear_write) == 296 && offsetof(KilnItemsApi, rarity_rolls) == 320 &&
                      offsetof(KilnItemsApi, gear_upgrade) == 336 && offsetof(KilnItemsApi, gear_scale) == 344 &&
                      offsetof(KilnItemsApi, container_rename) == 368 && offsetof(KilnItemsApi, rename_status) == 376 &&
                      offsetof(KilnItemsApi, give_equip) == 384 && offsetof(KilnItemsApi, gear_scale_by) == 392 &&
                      offsetof(KilnItemsApi, read_marked) == 400 && offsetof(KilnItemsApi, perk_slots_read) == 408 &&
                      offsetof(KilnItemsApi, perk_slots_write) == 416 && offsetof(KilnItemsApi, item_configs_read) == 424 &&
                      offsetof(KilnItemsApi, item_configs_write) == 432 && sizeof(KilnItemsApi) == 440,
                  "peek appended one row without moving the v3 ABI; v4 appends after it, v5 (equip) after v4, v6 (sets) after v5, "
                  "v7 (socket_roll) after v6, v8 (gear) after v7, then the rarity rolls (P5), gear_upgrade (P3) and the scales (P7), "
                  "v9 (container_rename, rename_status) after v8, then give_equip, gear_scale_by and read_marked (0.2.0-dev.32.12) "
                  "without moving earlier rows");
    static_assert(sizeof(KilnItemsRequest) == 40 && sizeof(KilnItemsRequestEx) == 56 && offsetof(KilnItemsRequestEx, dye) == 40 &&
                      sizeof(KilnItemsSocketRoll) == 24,
                  "v7: the Ex request appends to the unchanged v1 request; the socket roll is 24 bytes");
    kitems::CompletedResults<KilnItemsResult> queue;
    KilnItemsResult out{};
    check(!queue.peek(1, &out), "uncommitted requests have no result");
    const auto first = result(1), second = result(2);
    queue.push_back(first); queue.push_back(second);
    check(queue.peek(2, &out) && std::memcmp(&out, &second, sizeof out) == 0,
          "save after inventory commit can copy the entire queued result before callback delivery");
    check(queue.peek(2, &out) && queue.peek(2, &out), "peeking neither consumes results nor fires callbacks");
    const auto& batch = queue.begin_delivery();
    check(batch.size() == 2 && batch[0].ticket == 1, "callbacks keep their original delivery order");
    check(queue.peek(1, &out) && queue.peek(2, &out),
          "save inside the first callback sees its own and every later committed result in the active batch");
    queue.push_back(result(3, 4));
    check(queue.peek(3, &out) && out.done == 4 && batch.size() == 2,
          "a newly committed result remains queued without invalidating the active callback pointers");
    queue.end_delivery();
    check(!queue.peek(1, &out) && !queue.peek(2, &out) && queue.peek(3, &out),
          "delivered results expire only after the whole callback batch returns");
    check(queue.begin_delivery().size() == 1 && queue.peek(3, &out), "the next batch delivers a result committed during callbacks");
    queue.end_delivery();
    check(queue.empty() && !queue.peek(3, &out), "no completed-result history grows after delivery");
    return failures ? 1 : 0;
}
