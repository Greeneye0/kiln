// SPDX-License-Identifier: MIT
#include <atomic>
#include <cassert>
#include <cstdio>
#include <cstring>
#include <string_view>

#include "nlohmann/json.hpp"
#include "services/kiln_build.h"
#include "../../time/include/kiln_worldstate.h"

namespace {
KilnOwner g_owner = 1;
std::atomic<const KilnWorldStateApi*> g_ws{};
std::atomic<uint32_t> g_ws_build{2};
bool tick_thread() { return true; }
void props_scale_caps() {}
KilnResult guarded(const char*, auto fn) { return fn(); }
KilnResult prop_place(const KilnBuildProp* p, KilnEntity* out) {
    assert(p->template_guid.b[0]);
    *out = 17;
    return KILN_OK;
}
#include "prop_note.inc"

std::string name;
KilnResult KILN_CALL note(KilnOwner owner, uint32_t field, KilnStr args, KilnStr receipt, KilnStr) {
    assert(owner == 5 && field == 2);
    name = nlohmann::json::parse(sv(args)).at("template").get<std::string>();
    assert(nlohmann::json::parse(sv(receipt)).at("entity") == "e:17");
    return KILN_OK;
}
}  // namespace

int main() {
    KilnWorldStateApi ws{};
    ws.noted = &note;
    g_ws = &ws;
    KilnBuildProp p{};
    p.size = sizeof p;
    p.template_guid.b[0] = 1;
    p.template_name = {"oak", 3};
    assert(place_for(5, &p, nullptr, "test") == KILN_OK && name == "oak");
    p.template_name = {nullptr, 80};
    assert(place_for(5, &p, nullptr, "test") == KILN_OK && name.empty());
    p.template_name = {"a\xff", 2};
    assert(place_for(5, &p, nullptr, "test") == KILN_OK && name == "a\xef\xbf\xbd");
    std::puts("PASS prop notes with valid, missing and invalid UTF-8 names");
}
