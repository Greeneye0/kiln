// SPDX-License-Identifier: MIT
// The actual private content helper and its text shards, over the existing fake game/services.
#define main legacy_text_main
#include "text_test.cpp"
#undef main

// The link keeps sync_world's clone and registry paths, whose kitbash and registry_live.cpp pieces are not built here. Their
// stubs are text_test.cpp's (since 72faf0567, 12-13), included above: a second copy here no longer compiled. No case here
// runs them: the only world start below is a server world's, and world_started returns before sync_world for it, so their
// answers are never read (b-332 review). A case that does reach them gets text_test.cpp's answers: nothing registers.

namespace {
int boot_checks = 0;
#define CHECK(value) do { ++boot_checks; check((value), #value); } while (0)
KilnSessionInfo boot_session{};
KilnResult KILN_CALL session(KilnSessionInfo* out) { *out = boot_session; return KILN_OK; }
std::string result;
KilnResult call(uint32_t operation, KilnOwner owner, const std::string& text = "", uint32_t kind = 0) {
    char report[2048]{};
    size_t length = 0;
    const auto rc = kc::kc_nc_boot_pack_v1(operation, owner, kind, text.data(), text.size(), report, sizeof report, &length);
    result = report;
    return rc;
}
const kc::TextEntry* entry(uint32_t tag) {
    const auto* shard = kc::text_shard(tag).load();
    if (!shard) return nullptr;
    const auto found = shard->find(tag);
    return found == shard->end() ? nullptr : found->second;
}
std::string item(const char* guid, const char* name, const char* display) {
    return kc::json{{"guid", guid}, {"name", name}, {"base", "TestBase"}, {"displayName", display}}.dump();
}
}
int main() {
    using namespace kc::bootpack;
    fake::api.session = &session;
    kc::N.on = true;
    const std::string blocks = R"({"village:post":{"template":"NPC_Workshop_Fisher_Trader","combat":{}}})";
    CHECK(call(NpcBlocks, 10, blocks) == KILN_OK && npc_blocks == blocks);
    CHECK(call(NpcBlocks, 10, "{}") == KILN_OK && npc_blocks == "{}");
    CHECK(!kc::g_boot_text_undo.count(10));
    const auto definition = item("12345678-1234-5678-9234-123456789abc", "BootItem", "owned text");
    uint8_t guid[16]{}, tag_guid[16]{};
    kc::guid_parse("12345678-1234-5678-9234-123456789abc", guid);
    kc::derive_guid(guid, kc::kTextPurpose[0], tag_guid);
    const auto tag = kc::fnv1a(tag_guid, 16);
    kc::set_text(tag, "original");
    const auto* original = entry(tag);
    CHECK(call(Begin, 10, R"({"mod":"body-mod"})") == KILN_OK);
    CHECK(call(Define, 10, definition, KILN_CONTENT_ITEMS) == KILN_OK);
    CHECK(kc::g_defs.size() == 1);
    CHECK(kc::g_defs.front()->owner_label == "bootpack:body-mod");
    CHECK(kc::g_defs.front()->mod == "body-mod");
    CHECK(entry(tag) != original);
    const auto bad = item("22345678-1234-5678-9234-123456789abc", "invalid/name", "bad");
    CHECK(call(Define, 10, bad, KILN_CONTENT_ITEMS) != KILN_OK);
    kc::set_text(99, "independent writer");
    const auto* unrelated = entry(99);
    CHECK(call(Abort, 10) == KILN_OK);
    CHECK(kc::g_defs.empty());
    CHECK(entry(tag) == original);
    CHECK(entry(99) == unrelated);
    CHECK(call(Abort, 10) == KILN_OK);

    CHECK(call(Begin, 11, R"({"mod":"first"})") == KILN_OK);
    CHECK(call(Define, 11, definition, KILN_CONTENT_ITEMS) == KILN_OK);
    CHECK(call(Finish, 11) == KILN_OK);
    CHECK(call(Text, 11, R"({"tag":42,"texts":"closed"})") == KILN_ERR_UNAVAILABLE);
    CHECK(call(Begin, 12, R"({"mod":"second"})") == KILN_OK);
    CHECK(call(Define, 12, definition, KILN_CONTENT_ITEMS) != KILN_OK);
    CHECK(call(Abort, 12) == KILN_OK);
    CHECK(kc::g_defs.size() == 1 && kc::g_defs.front()->owner == 11);
    kc::g_defs.front()->error = "injected registry refusal";
    std::vector<kc::BootFailed> failed;
    kc::nc_boot_failed(&failed);
    CHECK(failed.size() == 1 && failed.front().mod == "first");
    CHECK(call(Abort, 11) == KILN_OK); // enclosing OnBoot can still withdraw a finished pack
    CHECK(kc::g_defs.empty() && entry(tag) == original);

    // Exercise the two lookup owners directly. Aborting a definition may only undo its own shard.
    kc::GameTextApplied stock;
    stock.tag = 44;
    stock.fallback = 45;
    {
        std::lock_guard lock(kc::g_text_mu);
        stock.entry = kc::publish_game_text_locked(stock.tag, {{"*", "stock edit"}}, stock.fallback);
    }
    CHECK(call(Begin, 16, R"({"mod":"overlay"})") == KILN_OK);
    CHECK(call(Text, 16, R"({"tag":44,"texts":"temporary"})") == KILN_OK);
    CHECK(kc::text_entry(stock.tag) != stock.entry && !kc::text_fallback(stock.tag));
    CHECK(call(Abort, 16) == KILN_OK);
    CHECK(!entry(stock.tag) && kc::text_entry(stock.tag) == stock.entry && kc::text_fallback(stock.tag) == stock.fallback);
    kc::drop_game_text(stock);
    CHECK(!kc::text_entry(stock.tag) && !kc::text_fallback(stock.tag));

    CHECK(call(Begin, 13, R"({"mod":"conflict"})") == KILN_OK);
    CHECK(call(Text, 13, R"({"tag":42,"texts":"owned"})") == KILN_OK);
    CHECK(call(Text, 13, R"({"tag":43,"texts":"new tag"})") == KILN_OK);
    const auto* added = entry(43);
    kc::set_text(42, "foreign writer");
    const auto* foreign = entry(42);
    CHECK(call(Abort, 13) == KILN_ERR_INTERNAL);
    CHECK(result.find("42") != std::string::npos);
    CHECK(entry(42) == foreign && entry(43) == added); // no shard was partly restored

    CHECK(call(Begin, 15, R"({"mod":"published"})") == KILN_OK);
    CHECK(call(Define, 15, definition, KILN_CONTENT_ITEMS) == KILN_OK);
    CHECK(call(Finish, 15) == KILN_OK);
    const auto* published_text = entry(tag);
    CHECK(kc::g_boot_text_undo.count(15) == 1);
    boot_session.sessions[KILN_WORLD_SERVER] = 1;
    KilnWorldEvent started{};
    started.kind = KILN_WORLD_SERVER;
    started.event = KILN_WORLD_STARTED;
    kc::on_world(&started, nullptr);
    CHECK(kc::g_boot_text_undo.empty());
    CHECK(kc::g_defs.size() == 1 && kc::g_defs.front()->owner == 15);
    CHECK(entry(tag) == published_text && entry(42) == foreign);
    CHECK(call(Abort, 15) == KILN_ERR_UNAVAILABLE);
    CHECK(call(Begin, 14, R"({"mod":"too-late"})") == KILN_ERR_UNAVAILABLE);
    CHECK(call(NpcBlocks, 10, blocks) == KILN_ERR_UNAVAILABLE && npc_blocks == "{}");
    CHECK(!kc::g_boot_text_undo.count(14));
    std::printf("boot content: %d checks, %d failed\n", boot_checks, failures);
    return failures ? 1 : 0;
}
