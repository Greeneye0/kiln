// SPDX-License-Identifier: MIT
#include "../completed_results.h"
#include "../../../core/abi/services/kiln_items.h"
#define KILN_ITEMS_IDLE_GATES_ONLY
#include "../items.cpp"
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
                      offsetof(KilnItemsApi, item_configs_write) == 432 && offsetof(KilnItemsApi, loot_status) == 440 &&
                      offsetof(KilnItemsApi, loot_knowledge_take) == 496 && offsetof(KilnItemsApi, transfer_kept_amount) == 528 &&
                      sizeof(KilnItemsApi) == 576,
                  "peek appended one row without moving the v3 ABI; v4 appends after it, v5 (equip) after v4, v6 (sets) after v5, "
                  "v7 (socket_roll) after v6, v8 (gear) after v7, then the rarity rolls (P5), gear_upgrade (P3) and the scales (P7), "
                  "v9 (container_rename, rename_status) after v8, then give_equip, gear_scale_by and read_marked (0.2.0-dev.32.12) "
                  "without moving earlier rows, then loot (1.0)");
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

    // P1-8: QueueIdleFlags mirrors all request/result/keep states so idle ticks and program updates avoid g_mu.
    kitems::detail::QueueIdleFlags flags;
    check(!flags.has_pending() && !flags.has_program_work() && !flags.has_fuel_work() && !flags.has_move_pending() &&
              !flags.has_done() && !flags.has_fuel_done() && !flags.has_move_done() && !flags.has_refill_changes(),
          "idle flags start clear");
    flags.sync(true, false, false, false, false, false, false, false);
    check(flags.has_pending() && flags.has_program_work() && !flags.has_fuel_work() && !flags.has_move_pending() &&
              !flags.has_done(),
          "give/take pending wakes expire and program_body only");
    flags.sync(false, false, false, true, false, false, false, false);
    check(!flags.has_pending() && flags.has_program_work() && flags.has_fuel_work() && !flags.has_refill_changes(),
          "keep-full wakes program_body and run_fuel_jobs without waking expire or deliver_refills");
    flags.sync(false, false, true, false, false, false, false, false);
    check(flags.has_pending() && flags.has_program_work() && flags.has_move_pending() && !flags.has_fuel_work(),
          "move pending wakes expire, program_body, and run_move_jobs");
    flags.sync(false, false, false, true, true, true, true, true);
    check(!flags.has_pending() && flags.has_done() && flags.has_fuel_done() && flags.has_move_done() &&
              flags.has_refill_changes(),
          "completed batches and refill changes wake each delivery path independently");
    flags.sync(false, false, false, false, false, false, false, false);
    check(!flags.has_pending() && !flags.has_program_work() && !flags.has_fuel_work() && !flags.has_move_pending() &&
              !flags.has_done() && !flags.has_fuel_done() && !flags.has_move_done() && !flags.has_refill_changes(),
          "clearing all queues returns every idle gate to false");
    return failures ? 1 : 0;
}
