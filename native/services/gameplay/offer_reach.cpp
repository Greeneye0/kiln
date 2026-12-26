// SPDX-License-Identifier: MIT
// gate: binder gameplay (server and prediction read the same per-offer geometry in interaction_query_new)
#include "internal.h"
#include "offer_reach_core.h"
#include "game_functions/gameplay.g.h"
#include <memory>
#include <unordered_map>

namespace kg {
namespace {
namespace gf = kiln::gate::functions;
using offer_reach::Shape;
using Shapes = std::unordered_map<uint32_t, Shape>;
std::atomic<std::shared_ptr<const Shapes>> current;
std::mutex writer;
bool installed = false, authoritative = false;

void after_distance(gf::gameplay::offerDistance::AfterEvent& ev) {
    if (ev.caller() != fn.offer_distance_ret || ev.unwinding() || ev.cancelled() || !ev.feet) return;
    auto shapes = current.load(std::memory_order_acquire);
    if (!shapes) return;
    const auto it = shapes->find(ev.root);
    // This caller passes a pointer to its own stack. Inspect it only for a matching root.
    if (it != shapes->end()) ev.set_result(offer_reach::score(it->second, static_cast<const float*>(ev.feet)));
}

// A host has both worlds in this process. The authoritative snapshot covers both.
// On a joined client the only writer is the handler for the server's channel.
KilnResult KILN_CALL publish(const Shape* rows, uint32_t count, uint8_t server) {
    std::lock_guard lock(writer);
    if (!server && authoritative) return KILN_ERR_UNAVAILABLE;
    if (!count) {
        current.store(nullptr, std::memory_order_release);
        authoritative = false;
        return KILN_OK;
    }
    if (!rows) return KILN_ERR_INVALID_ARGUMENT;
    auto shapes = std::make_shared<Shapes>();
    shapes->reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
        if (!offer_reach::valid(rows[i]) || !shapes->emplace(rows[i].entity, rows[i]).second)
            return KILN_ERR_INVALID_ARGUMENT;
    }
    if (!installed) {
        if (!gf::bound() || !gf::gameplay::offerDistance::is_resolved()) return KILN_ERR_UNAVAILABLE;
        auto sub = gf::gameplay::offerDistance::after(g_owner, &after_distance, 0, KILN_GF_SUB_CHECKED,
                                                     "gameplay/OfferDistance");
        if (!sub) return sub.status();
        (void)sub.detach();
        installed = true;
    }
    authoritative = server != 0;
    current.store(std::move(shapes), std::memory_order_release);
    return KILN_OK;
}

struct Table {
    KilnServiceHeader header;
    decltype(&publish) update;
};
const Table table{{sizeof(Table), 1}, &publish};
}  // namespace

void offer_reach_stop(bool server) {
    std::lock_guard lock(writer);
    if (server != authoritative) return;
    current.store(nullptr, std::memory_order_release);
    authoritative = false;
}

KilnResult offer_reach_register(KilnOwner owner) {
    if (!fn.offer_distance_ret)
        return KILN_ERR_UNAVAILABLE;
    return g_api->register_service(owner, kstr("kiln.internal.offer_reach"), &table);
}
}  // namespace kg
