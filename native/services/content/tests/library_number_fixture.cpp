// SPDX-License-Identifier: MIT
// Isolated test process, single staged Market registry. Give the real C# contributor the
// unchanged v1 table. Only the managed test host sees the separate application evidence.
#include "../registry/declared_table.h"
#include <cstring>

using namespace kc::registry;
using namespace kc::registry::declared;

namespace {
Host prices;
std::shared_ptr<NumberView> watched;
uint64_t rates = 0;
uint64_t overlay = 0;
constexpr uint64_t competitor = 987654321;

std::string mod(KilnOwner owner, bool* revoked) {
    *revoked = !owner || owner != rates;
    return *revoked ? "" : "rates";
}
}  // namespace

extern "C" {
void price_close() {
    watched.reset();
    prices.reset();
    overlay = rates = 0;
}

const KilnRegistryDeclaredApi* price_stage(const char* text, size_t size) {
    price_close();
    Schema schema;
    std::vector<std::string> reasons;
    if (!text || !prices.declare_text(std::string(text, size), "market", "registries/prices.json", 0, false, schema, &reasons))
        return nullptr;
    prices.merge_into(&schema);
    BaseModel base;
    prices.base_into(&base);
    prices.take(compose(schema, base, {}, {}), {});
    watched = prices.watch_number({"market:prices", "market:torch", "price"}, "rates", "starter");
    TableEnv env;
    env.bound_mod = mod;
    return watched ? table(env, &prices) : nullptr;
}

void price_owner(uint64_t owner) {
    if (rates) prices.owner_gone(rates);
    rates = owner;
}

int price_mask(int enabled) {
    if (!enabled) {
        if (!overlay || prices.revert(competitor, overlay) != KILN_OK) return 0;
        overlay = 0;
        return 1;
    }
    std::string report;
    const char* batch = R"({"ir":1,"mod":"other","stage":"alter","edits":[
        {"registry":"market:prices","select":{"id":"market:torch"},"field":"price","op":120}]})";
    return !overlay && prices.change(competitor, "other", batch, &overlay, &report) == KILN_OK && overlay;
}

int price_current(uint64_t revision) { return watched && watched->current(revision); }

int price_read(uint64_t* values, char* version) {
    if (!watched) return 0;
    auto row = watched->read();
    if (!row.revision || row.version.size() >= 32) return 0;
    values[0] = row.revision;
    values[1] = uint64_t(row.value);
    values[2] = uint64_t(row.minimum);
    values[3] = uint64_t(row.maximum);
    values[4] = uint64_t(row.fallback);
    values[5] = uint64_t(row.ops);
    values[6] = uint64_t(row.applies);
    values[7] = row.contributor;
    values[8] = row.accepted;
    values[9] = row.effective;
    std::memcpy(version, row.version.c_str(), row.version.size() + 1);
    return 1;
}
}
