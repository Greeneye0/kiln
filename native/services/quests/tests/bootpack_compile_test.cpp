// SPDX-License-Identifier: MIT
// Real compile failures at the per-mod boundary; reuse the synthetic resource store, not the fake compiler.
#define main memory_regression_main
#include "quest_layout_fixture.h"
#include "bootpack_memory_test.cpp"
#undef main
#include "body_fixture.h"
#include <set>

namespace {
ModInput knowledge_mod(const char* id) {
    ModInput mod;
    mod.id = id;
    mod.documents = {ojson{{"knowledge", {{"seen", {{"scope", "both"}}}}}}};
    return mod;
}
// resource_data sees the last layer of a template. The quest author only asks for a clone.
// Combat, if present, came from another mod's earlier patch. Opaque payloads must survive intact.
void quest_clone_keeps_served_components() {
    Guid source;
    CHECK(parse_guid("12345678-1234-5678-9234-123456789abc", &source));
    for (bool patched : {false, true}) {
        Store store;
        store.layers.push_back({50, source, kTypeTemplate, body_fixture::fisher()});
        if (patched)
            store.layers.push_back({51, source, kTypeTemplate,
                body_fixture::fisher({{"Enemy01BehaviorState", 16}, {"Health", 8}})});
        const Bytes served = store.layers.back().bytes;
        ModInput mod = knowledge_mod("village");
        mod.documents.push_back(ojson::parse(R"({"npcs":{"helper":{"template":"12345678-1234-5678-9234-123456789abc","clone":true}}})"));
        const auto result = bootpack::build({mod}, store.backend());
        CHECK(!result.stopped && result.errors.empty() && result.applied.size() == 1);
        const auto clone = derive_guid(mod.id, "npc", "helper");
        const auto it = std::find_if(store.layers.begin(), store.layers.end(), [&](const Store::Layer& l) {
            return l.type == kTypeTemplate && l.guid == clone;
        });
        CHECK(it != store.layers.end() && clone != source);
        if (it == store.layers.end()) continue;
        CHECK(body_fixture::component(it->bytes, "ActiveNpcState") != 0);
        for (const auto& [name, size] : {std::pair{"Enemy01BehaviorState", 16u}, std::pair{"Health", 8u}}) {
            const size_t from = body_fixture::component(served, name), to = body_fixture::component(it->bytes, name);
            CHECK((to != 0) == patched);
            if (patched) CHECK(from && to && from + size <= served.size() && to + size <= it->bytes.size() &&
                               !std::memcmp(served.data() + from, it->bytes.data() + to, size));
        }
        CHECK(store.layers[patched ? 1 : 0].bytes == served);
    }
}
// Quests.DefineNpcCopies exports plain non-roster clones. Each one must have
// its own command identity even though the game supplied the very same body.
void villager_copies_have_independent_ids() {
    Guid source;
    CHECK(parse_guid("12345678-1234-5678-9234-123456789abc", &source));
    Store store;
    const Bytes body = body_fixture::fisher();
    store.layers.push_back({50, source, kTypeTemplate, body});
    auto mod = knowledge_mod("village");
    ojson npcs = ojson::object();
    for (const auto* key : {"dock_copy_0", "dock_copy_1", "dock_copy_2"}) {
        const auto id = derive_guid(mod.id, "npc", key);
        npcs[key] = {{"template", guid_text(source)},
                      {"clone", {{"guid", guid_text(id)}, {"name", std::string("Kiln_village_") + key + "_98765432"}}}};
    }
    mod.documents.push_back({{"npcs", npcs}});
    const auto result = bootpack::build({mod}, store.backend());
    CHECK(!result.stopped && result.errors.empty() && result.applied.size() == 1);
    std::set<uint32_t> ids;
    for (const auto* key : {"dock_copy_0", "dock_copy_1", "dock_copy_2"}) {
        const auto id = derive_guid(mod.id, "npc", key);
        const auto it = std::find_if(store.layers.begin(), store.layers.end(), [&](const Store::Layer& layer) {
            return layer.type == kTypeTemplate && layer.guid == id;
        });
        CHECK(it != store.layers.end());
        if (it == store.layers.end()) continue;
        const size_t active = body_fixture::component(it->bytes, "ActiveNpcState");
        CHECK(active && active + 4 <= it->bytes.size());
        if (!active || active + 4 > it->bytes.size()) continue;
        uint32_t npc = 0;
        std::memcpy(&npc, it->bytes.data() + active, 4);
        CHECK(npc == fnv(id) && npc != fnv(source) && ids.insert(npc).second);
    }
    CHECK(ids.size() == 3 && store.layers.front().bytes == body);
    CHECK(std::none_of(store.layers.begin(), store.layers.end(), [](const auto& layer) { return layer.type == kTypeNpcs; }));
}

void combat_is_applied_to_the_selected_block_alone() {
    Guid source;
    CHECK(parse_guid("e7666cd3-e530-4f9d-9586-519e4ab969dc", &source));
    for (bool refuse : {false, true}) {
        Store store;
        const Bytes civilian = body_fixture::fisher();
        store.layers.push_back({50, source, kTypeTemplate, civilian});
        auto backend = store.backend();
        int calls = 0;
        backend.game.combat = [&](const std::string& id, const Guid& base, const uint8_t* data, size_t len, Bytes* copy, std::string* why) {
            ++calls;
            CHECK(base == source && len == civilian.size() && !std::memcmp(data, civilian.data(), len));
            if (id != "village:watch") return true;
            if (refuse) return *why = "the combat patch failed", false;
            *copy = body_fixture::fisher({{"Enemy01BehaviorState", 16}, {"Health", 8}});
            return true;
        };
        auto mod = knowledge_mod("village");
        mod.block_clones = {"watch", "other"};
        for (const auto* name : {"watch", "other", "quest"})
            mod.documents.push_back({{"npcs", {{name, {{"template", guid_text(source)}, {"clone", true}}}}}});
        const auto result = bootpack::build({mod}, backend);
        CHECK(!result.stopped && store.layers[0].bytes == civilian);
        if (refuse) {
            CHECK(result.applied.empty() && store.layers.size() == 1 && !result.errors.empty());
            continue;
        }
        CHECK(calls == 2 && result.applied.size() == 1);
        for (const auto* name : {"watch", "other", "quest"}) {
            const auto it = std::find_if(store.layers.begin(), store.layers.end(), [&](const Store::Layer& l) {
                return l.type == kTypeTemplate && l.guid == derive_guid("village", "npc", name);
            });
            CHECK(it != store.layers.end());
            if (it == store.layers.end()) continue;
            CHECK(body_fixture::component(it->bytes, "ActiveNpcState"));
            for (const auto* component : {"Enemy01BehaviorState", "Health"})
                CHECK((body_fixture::component(it->bytes, component) != 0) == (std::string(name) == "watch"));
        }
    }
}
void missing_template_refuses_only_its_mod() {
    Store store;
    const auto backend = store.backend();
    auto first = knowledge_mod("a-good");
    auto missing = knowledge_mod("b-missing");
    missing.documents.push_back(ojson::parse(R"({"npcs":{"helper":{"template":"12345678-1234-5678-9234-123456789abc","clone":true}}})"));
    auto after = knowledge_mod("c-after");
    const auto result = bootpack::build({first, missing, after}, backend);
    CHECK(!result.stopped);
    CHECK(result.applied.size() == 2);
    std::vector<std::string> committed;
    for (const auto& applied : result.applied) committed.push_back(applied.mod);
    CHECK(committed == (std::vector<std::string>{"a-good", "c-after"}));
    CHECK(result.errors.size() == 1);
    if (!result.errors.empty()) {
        CHECK(result.errors.front().find("b-missing") != std::string::npos);
        CHECK(result.errors.front().find("template 12345678-1234-5678-9234-123456789abc") != std::string::npos);
    }
    CHECK(store.layers.size() == 2);
    if (!store.layers.empty()) {
        const auto& bytes = store.layers.back().bytes;
        for (const auto* id : {"a-good", "c-after"})
            CHECK(knowledge_find(bytes.data(), bytes.size(), false, derive_id(id, "know", "seen")) != nullptr);
        CHECK(knowledge_find(bytes.data(), bytes.size(), false, derive_id("b-missing", "know", "seen")) == nullptr);
    }
}
void shared_reads_still_stop_everything() {
    for (const auto& [type, resource] : {std::pair{kTypeKnowledge, kGuidKnowledge},
                                      std::pair{kTypeJournal, kGuidJournal}, std::pair{kTypeNpcs, kGuidNpcs}}) {
        Store store;
        auto backend = store.backend();
        const auto read = backend.game.read;
        backend.game.read = [=](const Guid& guid, uint32_t requested, const uint8_t** p, size_t* n) {
            return requested != type && read(guid, requested, p, n);
        };
        auto mod = knowledge_mod("shared");
        if (type == kTypeJournal)
            mod.documents.push_back(ojson::parse(R"({"quests":{"q":{"name":"Quest","steps":[{"id":"s","text":"Step"}]}}})"));
        if (type == kTypeNpcs)
            mod.documents.push_back(ojson::parse(R"({"npcs":{"helper":{"template":"12345678-1234-5678-9234-123456789abc","clone":true,"roster":{}}}})"));
        const auto result = bootpack::build({mod, knowledge_mod("after-shared")}, backend);
        CHECK(result.stopped);
        CHECK(result.stopped_mods == (std::vector<std::string>{"shared"}));
        CHECK(result.reason.find(resource) != std::string::npos);
        CHECK(result.applied.empty() && store.layers.empty() && store.next_owner == 0);
    }
}
}
int main() {
    quest_fixture::use();  // the game's quest layouts, as every supported build has them
    quest_clone_keeps_served_components();
    villager_copies_have_independent_ids();
    combat_is_applied_to_the_selected_block_alone();
    missing_template_refuses_only_its_mod();
    shared_reads_still_stop_everything();
    std::printf("bootpack compile: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
