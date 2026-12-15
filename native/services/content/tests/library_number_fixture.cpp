// SPDX-License-Identifier: MIT
// Isolated test process, one staged registry at a time. Give the real C# contributor the
// unchanged v1 table. Only the managed test host sees the separate application evidence.
#include "../registry/declared_table.h"
#include "../registry/library_numbers.h"

using namespace kc::registry;
using namespace kc::registry::declared;

namespace {
Host prices;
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
    prices.reset();
    overlay = rates = 0;
}

const KilnRegistryDeclaredApi* price_stage(const char* text, size_t size, const char* owner, const char* file) {
    price_close();
    Schema schema;
    std::vector<std::string> reasons;
    if (!text || !owner || !file || !prices.declare_text(std::string(text, size), owner, file, 0, false, schema, &reasons, true))
        return nullptr;
    prices.merge_into(&schema);
    BaseModel base;
    prices.base_into(&base);
    prices.take(compose(schema, base, {}, {}), {});
    TableEnv env;
    env.bound_mod = mod;
    return table(env, &prices);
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

const NumberReader* price_numbers() {
    static const auto reader = library_numbers(prices);
    return &reader;
}
}
