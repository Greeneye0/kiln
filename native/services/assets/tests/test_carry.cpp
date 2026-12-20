// SPDX-License-Identifier: MIT
// kiln.assets on the host: an override that keeps the game's layout (KILN_ASSET_PUT_GAME_LAYOUT, carry.cpp, 0.2.0-dev.32.14)
// follows later changes of the game's own copy. The trap it closes (nyss-points): once Kiln serves an override of a game
// resource, the game reads Kiln's copy, and another writer that finds the resource through the resource service's own index
// (hosted ShroudForge's guarded write) writes a copy nobody reads. The real store (store.cpp, carry.cpp, catalog.cpp,
// util.cpp, registry.cpp) with the game faked as test_store.cpp fakes it (this file includes it, without its main). No game,
// no Wine.
//   test_carry            every case, in order
#define main store_test_main
#include "test_store.cpp"
#undef main

#include <chrono>
#include <memory>
#include <thread>

#include "services/kiln_types.h"

namespace {

// kiln.types, faked: a few types, enough for the maps carry.cpp builds (a type is a FakeType behind the opaque pointer).
struct FakeType {
    KilnTypeInfo info{};
    std::vector<KilnTypeField> fields;
    std::string name;
};
std::vector<std::unique_ptr<FakeType>> g_fake_type_list;
std::unordered_map<uint32_t, const FakeType*> g_fake_type_hash;
const KilnType* kt(const FakeType* t) { return reinterpret_cast<const KilnType*>(t); }
const FakeType* fake_type(uint32_t kind, uint32_t size, const FakeType* inner, const char* name, uint32_t hash = 0,
                          std::vector<std::pair<uint64_t, const FakeType*>> fields = {}) {
    auto t = std::make_unique<FakeType>();
    t->name = name;
    t->info.size = sizeof t->info;
    t->info.kind = static_cast<uint8_t>(kind);
    t->info.type_size = size;
    t->info.hash = hash;
    t->info.inner = kt(inner);
    t->info.field_count = static_cast<uint32_t>(fields.size());
    for (const auto& [offset, type] : fields) t->fields.push_back(KilnTypeField{KilnStr{"f", 1}, kt(type), offset});
    t->info.qualified_name = KilnStr{t->name.c_str(), t->name.size()};
    t->info.name = t->info.qualified_name;
    if (hash) g_fake_type_hash[hash] = t.get();
    g_fake_type_list.push_back(std::move(t));
    return g_fake_type_list.back().get();
}
const KilnType* KILN_CALL fake_type_by_hash(uint32_t hash) {
    const auto it = g_fake_type_hash.find(hash);
    return it == g_fake_type_hash.end() ? nullptr : kt(it->second);
}
KilnResult KILN_CALL fake_type_info(const KilnType* type, KilnTypeInfo* out) {
    if (!type || !out) return KILN_ERR_INVALID_ARGUMENT;
    *out = reinterpret_cast<const FakeType*>(type)->info;
    return KILN_OK;
}
KilnResult KILN_CALL fake_type_field(const KilnType* type, uint32_t index, KilnTypeField* out) {
    const auto* t = reinterpret_cast<const FakeType*>(type);
    if (!t || !out || index >= t->fields.size()) return KILN_ERR_NOT_FOUND;
    *out = t->fields[index];
    return KILN_OK;
}

constexpr uint32_t kCarryType = 0x0badc0deu;  // a made-up type: kiln.types (faked) maps it as bytes, every one a scalar
constexpr uint32_t kRootType = 0x5ca1ab1eu;   // test::Root (below): scalars, a blob array of rewards, a GUID, padding
constexpr uint32_t kNoType = 0x0000beefu;     // a type kiln.types does not know
constexpr uint32_t kKnowHandle = 300, kPlainHandle = 301, kSpareHandle = 302;

std::string pattern(size_t n, char base) {  // distinct bytes, longer than any small-string buffer
    std::string s(n, '\0');
    for (size_t i = 0; i < n; ++i) s[i] = static_cast<char>(base + static_cast<char>(i % 23));
    return s;
}
std::string served(const Key& k) {  // what the game reads for the key: the served bytes for its handle
    const KilnAssetKey a = ak(k);
    const void* p = nullptr;
    size_t n = 0;
    return op_resource_data(&a, &p, &n) == KILN_OK ? std::string(static_cast<const char*>(p), n) : "<none>";
}
const void* served_ptr(const Key& k) {
    const KilnAssetKey a = ak(k);
    const void* p = nullptr;
    size_t n = 0;
    return op_resource_data(&a, &p, &n) == KILN_OK ? p : nullptr;
}
std::string& game_bytes(const Key& k) { return g_game[k].bytes; }
uint64_t bits_at(const std::string& s, size_t offset, uint32_t width) {
    uint64_t v = 0;
    std::memcpy(&v, s.data() + offset, width);
    return v;
}
uint64_t g_test_session = 1;
uint64_t test_session(void*) { return g_test_session; }
CarryWrite exchange(const Key& k, const std::string& expected_full, size_t offset, uint32_t width, uint64_t desired, uint64_t* observed,
                    uint64_t expected_session = 1) {
    return carry_exchange(k, expected_full.data(), expected_full.size(), offset, width, bits_at(expected_full, offset, width), desired, observed,
                          &test_session, nullptr, expected_session);
}
template <class T>
void put_at(std::string& s, size_t at, T v) {
    std::memcpy(&s[at], &v, sizeof v);
}

}  // namespace

int main() {
    KilnApi api{};
    api.log = log_line;
    api.service = fake_service;
    g_api = &api;
    g_self = 1;
    g_S = 1;
    // kiln.types: kCarryType is bytes (every one a numeric scalar); test::Root has fields of every kind carry.cpp tells apart
    static KilnTypesApi types{};
    types.header = {sizeof types, KILN_TYPES_VERSION};
    types.type_by_hash = &fake_type_by_hash;
    types.type_info = &fake_type_info;
    types.type_field = &fake_type_field;
    g_fake_types = &types;
    const FakeType* u8 = fake_type(KILN_TYPE_U8, 1, nullptr, "uint8");
    const FakeType* u32 = fake_type(KILN_TYPE_U32, 4, nullptr, "uint32");
    const FakeType* f32 = fake_type(KILN_TYPE_F32, 4, nullptr, "float32");
    const FakeType* guid = fake_type(KILN_TYPE_GUID, 16, nullptr, "keen::Guid");
    fake_type(KILN_TYPE_STATIC_ARRAY, 1u << 26, u8, "test::Bytes", kCarryType);
    const FakeType* reward = fake_type(KILN_TYPE_STRUCT, 8, nullptr, "test::Reward", 0, {{0, u32}, {4, u8}});
    const FakeType* rewards = fake_type(KILN_TYPE_BLOB_ARRAY, 8, reward, "keen::BlobArray<test::Reward>");
    fake_type(KILN_TYPE_STRUCT, 40, nullptr, "test::Root", kRootType, {{0, u32}, {4, u32}, {8, rewards}, {16, f32}, {20, guid}});
    on_resource_system_ready(1);
    const Key know = key("cb1eeb8b-1111-2222-3333-444444444444", kCarryType);
    const Key plain = key("cb1eeb8b-5555-6666-7777-888888888888", kCarryType);
    const Key spare = key("cb1eeb8b-9999-aaaa-bbbb-cccccccccccc", kCarryType);
    const Key fresh = key("cb1eeb8b-dddd-eeee-ffff-000000000000", kCarryType);
    g_game[know] = {kKnowHandle, pattern(64, 'A')};
    g_game[plain] = {kPlainHandle, pattern(32, 'a')};
    g_game[spare] = {kSpareHandle, pattern(32, '0')};
    const KilnOwner content = 41, quests = 42, mod = 43;
    const uint32_t layout = KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_GAME_LAYOUT;
    check(KILN_ASSET_PUT_GAME_LAYOUT == 8, "KILN_ASSET_PUT_GAME_LAYOUT is bit 8");

    // 1. Two Kiln layers, each composed over the bytes served before it: a value edit (kiln.content's registry field) and a
    //    table rebuilt past the end with its header rewritten (kiln.knowledge's auto layer for the mods' recipes).
    std::puts("-- 1: Kiln's layers of a game resource, put with KILN_ASSET_PUT_GAME_LAYOUT");
    std::string s1 = game_bytes(know);
    s1[17] = 'z';  // word 2: the registry's skill-point edit
    check(put(content, know, s1, layout) == KILN_OK && served(know) == s1, "the first layer is served");
    std::string s2 = read(know) + "TAILTAILTAILTAIL";
    s2[2] = 'h';  // word 0: the rebuilt table's header
    check(put(quests, know, s2, layout) == KILN_OK && served(know) == s2, "the second layer is served, the first beneath it");
    check(carry_tracked(know), "the key is carried");

    // 2. Another writer changes the game's own copy (a ShroudForge mod's guarded write through the resource service's index).
    std::puts("-- 2: a writer outside Kiln changes the game's copy after the layers");
    size_t mark = g_log.size();
    game_bytes(know)[9] = '1';   // word 1: no layer changed it
    game_bytes(know)[17] = '2';  // word 2: the registry's edit
    game_bytes(know)[40] = '3';  // word 5: no layer changed it
    game_bytes(know)[3] = '4';   // word 0: the auto layer's header
    const size_t carried = carry_poll();
    std::string now = served(know);
    check(carried == 2, "one pass carries the two words no layer changed (" + std::to_string(carried) + ")");
    check(now.size() == s2.size() && now[9] == '1' && now[40] == '3', "the game reads the other writer's values");
    check(now[17] == 'z' && now[3] == s2[3] && now[2] == 'h', "a word a Kiln layer changed keeps Kiln's value (Kiln's edit wins)");
    check(now.substr(64) == "TAILTAILTAILTAIL", "the layers' own data past the game copy's size is untouched");
    check(logged(mark, "carried 2", "cb1eeb8b-1111-2222-3333-444444444444"), "kiln.log names the key and the words carried");
    check(logged(mark, "keeps Kiln's value", "+0x10"), "kiln.log says a Kiln word kept its value (word 2)");
    check(logged(mark, "keeps Kiln's value", "+0x0"), "and the other (word 0)");

    // 3. The same places again: a carried word follows every later change; a Kiln word is logged once.
    std::puts("-- 3: later changes");
    mark = g_log.size();
    game_bytes(know)[9] = '5';
    game_bytes(know)[17] = '6';
    check(carry_poll() == 1 && served(know)[9] == '5' && served(know)[17] == 'z', "the next change of a carried word is carried too");
    check(!logged(mark, "keeps Kiln's value", "+0x10"), "a Kiln word's kept change is logged once");
    check(carry_poll() == 0, "nothing changed since: nothing carried");
    // a whole 8-byte scalar, written by the other writer at once
    for (size_t i = 24; i < 32; ++i) game_bytes(know)[i] = static_cast<char>('p' + (i - 24));
    check(carry_poll() == 1 && served(know).substr(24, 8) == game_bytes(know).substr(24, 8), "an 8-byte scalar arrives whole");

    // 4. carry_now: a reader about to use a range brings it in step at once (kiln.players' KnowledgePoints sum).
    std::puts("-- 4: carry_now");
    game_bytes(know)[41] = '7';
    game_bytes(know)[57] = '8';
    check(carry_now(served_ptr(know), 40, 8) == 1 && served(know)[41] == '7', "carry_now brings its range in step");
    check(served(know)[57] != '8', "and only its range");
    check(carry_now(game_bytes(know).data(), 0, 8) == 0 && carry_now(nullptr, 0, 8) == 0, "a pointer that is no carried copy: 0");
    check(carry_poll() == 1 && served(know)[57] == '8', "the pass carries the rest");

    // 5. A later Kiln layer composed over the served bytes: it claims what it changes, not the values carried before it.
    std::puts("-- 5: a later layer");
    std::string s3 = served(know);
    s3[33] = 'Q';  // word 4
    check(put(quests, know, s3, layout) == KILN_OK && served(know) == s3, "the auto layer is put again over the served bytes");
    game_bytes(know)[9] = '9';
    game_bytes(know)[33] = 'R';
    check(carry_poll() == 1 && served(know)[9] == '9' && served(know)[33] == 'Q', "a carried word stays the other writer's; the new edit is Kiln's");

    // 6. Loaded writes of Kiln's interpreter into the served copy (loaded_scalar_compare_exchange of a carried key).
    std::puts("-- 6: a scalar write into the served copy");
    uint64_t observed = 0;
    std::string before = served(know);
    check(exchange(know, before, 48, 4, 0x11223344u, &observed) == CarryWrite::written && bits_at(served(know), 48, 4) == 0x11223344u,
          "a scalar no layer changed is written into the served copy");
    check(carry_poll() == 0 && bits_at(served(know), 48, 4) == 0x11223344u, "the next pass leaves it (the game's copy did not change there)");
    check(exchange(know, served(know), 16, 1, 'x', &observed) == CarryWrite::kiln_word && served(know)[17] == 'z' && served(know)[16] != 'x',
          "a scalar in a word a Kiln layer changed: refused, Kiln's value stays");
    check(exchange(know, served(know), 64, 8, 1, &observed) == CarryWrite::outside, "a scalar past the game copy's size: refused");
    check(exchange(know, before, 48, 4, 0x55667788u, &observed) == CarryWrite::conflict && bits_at(served(know), 48, 4) == 0x11223344u,
          "a stale copy: a conflict, nothing written");
    std::string bad = served(know);
    bad[50] ^= 1;
    check(exchange(know, bad, 48, 2, 7, &observed) == CarryWrite::conflict, "a copy whose scalar differs: a conflict");
    check(exchange(plain, game_bytes(plain), 0, 4, 1, &observed) == CarryWrite::not_carried, "a key kiln.assets carries no copy of: not carried");

    // 7. The game's copy cannot be read, or moved: nothing is carried from bytes that may not be the resource's.
    std::puts("-- 7: an unreadable or moved game copy");
    g_fake_copy_faults = true;
    game_bytes(know)[10] = 'u';
    check(carry_poll() == 0 && served(know)[10] != 'u', "an unreadable copy: nothing carried");
    g_fake_copy_faults = false;
    check(carry_poll() == 1 && served(know)[10] == 'u', "carried once it reads again");

    // 8. Keys that are not carried.
    std::puts("-- 8: what is not carried");
    check(put(mod, plain, pattern(32, 'M'), KILN_ASSET_PUT_OVERRIDE) == KILN_OK && !carry_tracked(plain),
          "a mod's own replacement (no flag) is not carried");
    game_bytes(plain)[5] = '!';
    check(carry_poll() == 0 && served(plain) == pattern(32, 'M'), "the game's change does not reach the mod's bytes");
    check(put(content, fresh, pattern(16, 'N'), KILN_ASSET_PUT_NEW | KILN_ASSET_PUT_GAME_LAYOUT) == KILN_OK && !carry_tracked(fresh),
          "a new resource is not carried (the game has no copy of it)");
    check(put(content, spare, pattern(32, '0'), layout) == KILN_OK && carry_tracked(spare), "another override with the flag is carried");
    check(put(mod, spare, pattern(32, 'S'), KILN_ASSET_PUT_NEW) == KILN_OK && carry_tracked(spare) && served(spare) == pattern(32, '0') &&
              remove(mod, spare) == KILN_OK,
          "another owner's skipped put of the key (new, but the game has it) does not end carrying");
    check(remove(content, spare) == KILN_OK && !carry_tracked(spare) && by_handle(kSpareHandle) == "<not served>" && read(spare) == pattern(32, '0'),
          "removed: not carried, the game's own copy is read");
    check(carry_status_json().find("cb1eeb8b-1111-2222-3333-444444444444") != std::string::npos &&
              store_status_json().find("\"carried\"") != std::string::npos,
          "status lists the carried key");

    // 9. A put of the key without the flag ends carrying for it, for the process.
    std::puts("-- 9: a put without the flag");
    mark = g_log.size();
    check(put(mod, know, pattern(80, 'K'), KILN_ASSET_PUT_OVERRIDE) == KILN_OK && !carry_tracked(know), "a mod replaces the resource: carrying ends");
    check(logged(mark, "no longer", "cb1eeb8b-1111-2222-3333-444444444444"), "kiln.log says so with the key");
    game_bytes(know)[11] = 'w';
    check(carry_poll() == 0 && served(know) == pattern(80, 'K'), "the mod's bytes are served unchanged");
    check(remove(mod, know) == KILN_OK && !carry_tracked(know), "and it stays off when the mod's item goes");

    // Review: deterministic interleavings at the fault-guarded copy seam, with no real game or timing sleeps.
    const Key race = key("aa000001-1111-2222-3333-444444444444", kCarryType);
    g_game[race] = {310, pattern(32, 'A')};
    check(put(content, race, game_bytes(race), layout) == KILN_OK, "interleaving resource served");
    game_bytes(race)[8] = '1';
    g_fake_after_copy = [&] {
        game_bytes(race)[8] = '2';
        carry_poll();
    };
    carry_poll();
    check(served(race)[8] == '2', "an older scan cannot undo a newer scan");
    game_bytes(race)[8] = '3';
    g_fake_after_copy = [&] {
        remove(content, race);
        std::string replacement = game_bytes(race);
        replacement[16] = 'K';
        put(content, race, replacement, layout);
    };
    carry_poll();
    check(served(race)[8] == '3' && served(race)[16] == 'K', "a scan cannot merge across removal and re-serve");
    remove(content, race);

    const Key moving = key("aa000002-1111-2222-3333-444444444444", kCarryType);
    g_game[moving] = {311, pattern(32, 'A')};
    put(content, moving, game_bytes(moving), layout);
    std::string moved = game_bytes(moving);
    moved[8] = 'm';
    game_bytes(moving).swap(moved);
    mark = g_log.size();
    check(carry_poll() == 0 && !carry_tracked(moving) && served(moving)[8] != 'm', "a moved copy stops carrying");
    check(logged(mark, "no longer", "moved"), "a moved copy logs its stop");
    game_bytes(moving)[9] = 'n';
    check(carry_poll() == 0 && served(moving)[9] != 'n', "a moved copy stays off");
    remove(content, moving);

    const Key resizing = key("aa000003-1111-2222-3333-444444444444", kCarryType);
    g_game[resizing] = {312, pattern(32, 'A')};
    put(content, resizing, game_bytes(resizing), layout);
    game_bytes(resizing).resize(24);  // same allocation, different size
    mark = g_log.size();
    check(carry_poll() == 0 && !carry_tracked(resizing) && logged(mark, "no longer", "size"), "a size change stops and logs");
    remove(content, resizing);

    const Key oversized = key("aa000004-1111-2222-3333-444444444444", kCarryType);
    g_game[oversized] = {313, pattern(32, 'A')};
    g_fake_resource_size = (size_t{64} << 20) + 1;
    mark = g_log.size();
    put(content, oversized, game_bytes(oversized), layout);
    check(!carry_tracked(oversized) && logged(mark, "64 MiB", "aa000004"), "an oversized copy stops and logs at serve, not a later tick");
    g_fake_resource_size = 0;
    remove(content, oversized);

    const Key tail = key("aa000005-1111-2222-3333-444444444444", kCarryType);
    g_game[tail] = {314, pattern(19, 'A')};
    put(content, tail, game_bytes(tail), layout);
    game_bytes(tail)[8] = 'x';
    game_bytes(tail)[18] = 'y';
    check(carry_poll() == 1 && served(tail)[8] == 'x' && served(tail)[18] != 'y', "only complete aligned words carry, never a partial tail memcpy");
    remove(content, tail);

    const Key reverting = key("aa000006-1111-2222-3333-444444444444", kCarryType);
    g_game[reverting] = {315, pattern(32, 'A')};
    put(content, reverting, game_bytes(reverting), layout);
    std::string layer = served(reverting);
    layer[8] = 'K';
    put(quests, reverting, layer, layout);
    remove(quests, reverting);
    game_bytes(reverting)[8] = 'F';
    check(carry_poll() == 1 && served(reverting)[8] == 'F', "removing the claiming layer restores the older copy's claims");
    remove(content, reverting);

    const Key equal_game = key("aa000007-1111-2222-3333-444444444444", kCarryType);
    g_game[equal_game] = {316, pattern(32, 'A')};
    std::string edit = game_bytes(equal_game);
    edit[8] = 'K';
    put(content, equal_game, edit, layout);
    edit[8] = game_bytes(equal_game)[8];
    put(content, equal_game, edit, layout);
    game_bytes(equal_game)[8] = 'F';
    check(carry_poll() == 1 && served(equal_game)[8] == 'F', "re-putting the game's value releases the earlier claim");
    remove(content, equal_game);

    // 10. A carry between a layer's read and its put (review: the claim race). The put is compared with what the read could
    //     see: the stale unedited word is not claimed and takes the carried value; only the layer's own edit is claimed.
    std::puts("-- 10: a carry between a layer's read and its put");
    const Key compose_race = key("bb000001-1111-2222-3333-444444444444", kCarryType);
    g_game[compose_race] = {320, pattern(32, 'A')};
    put(content, compose_race, game_bytes(compose_race), layout);
    std::string composition = served(compose_race);
    composition[16] = 'K';  // the layer's only intended edit
    game_bytes(compose_race)[8] = '1';
    carry_poll();  // between the layer's read and put
    put(quests, compose_race, composition, layout);
    check(served(compose_race)[8] == '1', "the word the layer left as read takes the value carried since");
    game_bytes(compose_race)[8] = '2';
    carry_poll();
    check(served(compose_race)[8] == '2' && served(compose_race)[16] == 'K',
          "a carry between read and put must not claim the stale unedited word");
    remove(quests, compose_race);
    remove(content, compose_race);
    // kiln.content's restart fields: the same layer reads its own served copy again and puts it again with one more edit
    const Key reput = key("bb000003-1111-2222-3333-444444444444", kCarryType);
    g_game[reput] = {322, pattern(32, 'A')};
    std::string first = game_bytes(reput);
    first[16] = 'K';
    put(content, reput, first, layout);
    std::string again = read(reput);  // resource_read opens the read too
    game_bytes(reput)[8] = '1';
    carry_poll();
    again[24] = 'L';
    put(content, reput, again, layout);
    game_bytes(reput)[8] = '2';
    game_bytes(reput)[16] = 'x';
    game_bytes(reput)[24] = 'y';
    carry_poll();
    check(served(reput)[8] == '2' && served(reput)[16] == 'K' && served(reput)[24] == 'L',
          "a re-put of the same layer claims its edits only; the word carried between its read and put stays the other writer's");
    remove(content, reput);
    // Documented limit: a layer that read on another thread falls back to the copy served at its put.
    const Key elsewhere = key("bb000004-1111-2222-3333-444444444444", kCarryType);
    g_game[elsewhere] = {323, pattern(32, 'A')};
    put(content, elsewhere, game_bytes(elsewhere), layout);
    std::string theirs;
    std::thread([&] { theirs = served(elsewhere); }).join();
    theirs[16] = 'K';
    game_bytes(elsewhere)[8] = '1';
    carry_poll();
    put(quests, elsewhere, theirs, layout);
    game_bytes(elsewhere)[8] = '2';
    carry_poll();
    check(served(elsewhere)[8] == theirs[8] && served(elsewhere)[16] == 'K',
          "a cross-thread composition uses the documented put-time fallback, so a stale word can be claimed");
    remove(quests, elsewhere);
    remove(content, elsewhere);

    // 11. Only numeric scalars are carried: kiln.types' map of the resource, in both copies.
    std::puts("-- 11: only numeric scalars (kiln.types' map of the resource)");
    std::string root(64, '\0');
    std::memcpy(&root[0], "aaaabbbb", 8);  // a, b
    put_at<int32_t>(root, 8, 32);           // rewards: a blob array at +8 + 32 = 40, 3 of them
    put_at<uint32_t>(root, 12, 3);
    std::memcpy(&root[16], "cccc", 4);                // c
    std::memcpy(&root[20], "GGGGGGGGGGGGGGGG", 16);  // a GUID
    std::memcpy(&root[36], "pppp", 4);                // padding
    for (int i = 0; i < 3; ++i) std::memcpy(&root[40 + 8 * i], (std::string(4, static_cast<char>('I' + i)) + static_cast<char>('m' + i) + "qqq").data(), 8);
    const Key typed = key("cc000001-1111-2222-3333-444444444444", kRootType);
    g_game[typed] = {330, root};
    put(content, typed, root, layout);
    check(carry_status_json().find("\"scalarBytes\":27") != std::string::npos && carry_status_json().find("kiln.types test::Root") != std::string::npos,
          "the map: a, b, c and each reward's id and amount (27 bytes), from kiln.types test::Root");
    game_bytes(typed)[52] = 'M';  // reward 1's amount
    game_bytes(typed)[53] = 'Q';  // reward 1's padding
    game_bytes(typed)[16] = 'C';  // c
    game_bytes(typed)[25] = 'g';  // the GUID
    game_bytes(typed)[37] = 'P';  // padding
    carry_poll();
    std::string now_typed = served(typed);
    check(now_typed[52] == 'M' && now_typed[16] == 'C', "numeric scalars are carried");
    check(now_typed[53] == 'q' && now_typed[25] == 'G' && now_typed[37] == 'p', "padding and GUIDs are not, even in a word that is carried");
    mark = g_log.size();
    put_at<uint32_t>(game_bytes(typed), 12, 2);  // the game's copy's rewards count
    check(carry_poll() == 0 && !carry_tracked(typed) && logged(mark, "no longer", "layout") && served(typed).substr(8, 8) == root.substr(8, 8),
          "a blob header of the game's copy that changes is never carried, and ends carrying (logged)");
    remove(content, typed);
    // a layer moved the rewards past the game copy's end: their old place is read by nobody, so nothing is carried into it
    const Key moved_table = key("cc000002-1111-2222-3333-444444444444", kRootType);
    g_game[moved_table] = {331, root};
    std::string moved_layer = root + std::string(24, '\0');
    std::memcpy(&moved_layer[64], &root[40], 24);
    put_at<int32_t>(moved_layer, 8, 64 - 8);
    put(content, moved_table, moved_layer, layout);
    game_bytes(moved_table)[44] = 'Z';  // reward 0's amount, at its old place
    game_bytes(moved_table)[0] = 'A';
    carry_poll();
    check(served(moved_table)[44] == root[44] && served(moved_table)[68] == root[44] && served(moved_table)[0] == 'A',
          "a table a layer moved: its old place is not carried into; the values both copies read are");
    remove(content, moved_table);

    // 12. kiln.types has no map of the type: only ranges a Kiln service declared scalar are carried.
    std::puts("-- 12: no map: only declared ranges");
    const Key bare = key("cc000003-1111-2222-3333-444444444444", kNoType);
    g_game[bare] = {332, pattern(32, 'A')};
    put(content, bare, game_bytes(bare), layout);
    check(carry_tracked(bare) && carry_status_json().find("no ranges declared scalar") != std::string::npos,
          "a resource kiln.types cannot map is tracked, nothing carried yet (status says why)");
    game_bytes(bare)[9] = '1';
    game_bytes(bare)[11] = '3';
    check(carry_poll() == 0 && served(bare)[9] != '1', "nothing carried without a map");
    check(carry_scalars(served_ptr(bare), 8, 2, 8, 2) == 1 && carry_scalars(game_bytes(bare).data(), 0, 1, 1, 1) == 0,
          "carry_scalars declares ranges of a carried copy (1), of nothing else (0)");
    game_bytes(bare)[17] = '2';
    carry_poll();
    check(served(bare)[9] == '1' && served(bare)[17] == '2' && served(bare)[11] != '3', "the declared bytes are carried, the rest of their words is not");
    remove(content, bare);

    // 13. Lifetime: a stopping world (or the exit) parks carrying; a park waits for a read in flight.
    std::puts("-- 13: a stopping world parks carrying");
    const Key life = key("cc000004-1111-2222-3333-444444444444", kCarryType);
    g_game[life] = {333, pattern(32, 'A')};
    put(content, life, game_bytes(life), layout);
    carry_park("test: a world is stopping");
    game_bytes(life)[8] = '1';
    check(carry_poll() == 0 && carry_now(served_ptr(life), 8, 8) == 1 && served(life)[8] != '1', "parked: no pass and no carry_now reads the game's copy");
    check(exchange(life, served(life), 24, 4, 7, &observed) == CarryWrite::stale, "parked: a scalar write answers stale");
    carry_resume();
    check(carry_poll() == 1 && served(life)[8] == '1', "a world starts: carrying goes on");
    std::atomic<bool> parked_back{false};
    bool park_waited = false;
    std::thread parker;
    game_bytes(life)[9] = '2';
    g_fake_after_copy = [&] {
        parker = std::thread([&] {
            carry_park("test: a read in flight");
            parked_back = true;
        });
        std::this_thread::sleep_for(std::chrono::milliseconds(60));
        park_waited = !parked_back.load();
    };
    carry_poll();
    parker.join();
    check(park_waited && parked_back && served(life)[9] == '2', "a park waits for the read of the game's copy in flight, then returns");
    carry_resume();
    const std::string snap = served(life);
    g_test_session = 2;  // the session ended while the write waited for the lock
    check(exchange(life, snap, 24, 4, 7, &observed, 1) == CarryWrite::stale && served(life) == snap, "a scalar write of an ended session: stale, nothing written");
    g_test_session = 1;
    remove(content, life);

    // 14. Cost: at most 4 MiB of scalars per resource and 8 MiB in all; a pass reads at most 1 MiB; carry_now is not held up.
    std::puts("-- 14: budgets");
    const Key huge = key("cc000005-1111-2222-3333-444444444444", kCarryType);
    g_game[huge] = {334, std::string(size_t{5} << 20, 'h')};
    mark = g_log.size();
    put(content, huge, game_bytes(huge), layout);
    check(!carry_tracked(huge) && logged(mark, "4 MiB", "cc000005"), "a resource with more than 4 MiB of scalars is not carried (logged)");
    remove(content, huge);
    g_game.erase(huge);
    const Key big1 = key("cc000006-1111-2222-3333-444444444444", kCarryType), big2 = key("cc000007-1111-2222-3333-444444444444", kCarryType),
              big3 = key("cc000008-1111-2222-3333-444444444444", kCarryType);
    g_game[big1] = {335, std::string(size_t{3} << 20, 'b')};
    g_game[big2] = {336, std::string(size_t{3} << 20, 'c')};
    g_game[big3] = {337, std::string(size_t{3} << 20, 'd')};
    put(content, big1, game_bytes(big1), layout);
    put(content, big2, game_bytes(big2), layout);
    mark = g_log.size();
    put(content, big3, game_bytes(big3), layout);
    check(carry_tracked(big1) && carry_tracked(big2) && !carry_tracked(big3) && logged(mark, "8 MiB", "cc000008"),
          "past 8 MiB of scalars in all, the next resource is not carried (logged)");
    const size_t far = (size_t{5} << 19) + 8;  // 2.5 MiB in
    game_bytes(big1)[8] = '1';
    game_bytes(big1)[far] = '2';
    game_bytes(big2)[16] = '3';
    size_t most = 0;
    for (int i = 0; i < 8; ++i) {
        g_fake_copied = 0;
        carry_poll();
        most = std::max(most, g_fake_copied);
    }
    check(most <= (size_t{1} << 20) && served(big1)[8] == '1' && served(big1)[far] == '2' && served(big2)[16] == '3',
          "a pass reads at most 1 MiB of the game's copies (" + std::to_string(most) + " bytes); round robin reaches every key");
    const size_t there = (size_t{2} << 20) + 8;
    game_bytes(big2)[there] = '4';
    game_bytes(big1)[24] = '5';
    bool now_carried = false;
    g_fake_after_copy = [&] { now_carried = carry_now(served_ptr(big2), there, 8) == 1 && served(big2)[there] == '4'; };
    carry_poll();
    check(now_carried, "carry_now during a pass carries its own range at once (it never waits for the pass)");
    for (int i = 0; i < 8; ++i) carry_poll();
    check(served(big1)[24] == '5', "and the pass's own chunks are carried too");
    remove(content, big1);
    remove(content, big2);
    remove(content, big3);
    g_game.erase(big1), g_game.erase(big2), g_game.erase(big3);

    // Focused re-review: a different thread's unrelated read must not swallow a later explicit edit.
    const Key unrelated = key("dd000001-1111-2222-3333-444444444444", kCarryType);
    const std::string original = pattern(32, 'A');
    g_game[unrelated] = {340, original};
    put(content, unrelated, original, layout);
    std::thread([&] { (void)served(unrelated); }).join();
    game_bytes(unrelated)[8] = '1';
    carry_poll();
    std::string explicit_layer = original;  // deliberately restore the old value, not the game's current '1'
    explicit_layer[16] = 'K';
    put(quests, unrelated, explicit_layer, layout);
    check(served(unrelated)[8] == original[8], "an unrelated cross-thread read cannot erase an explicit layer edit");
    game_bytes(unrelated)[8] = '2';
    carry_poll();
    check(served(unrelated)[8] == original[8], "the explicit edit stays claimed after an unrelated cross-thread read");
    remove(quests, unrelated);
    remove(content, unrelated);

    // A header before the first numeric scalar still determines which bytes the map reaches.
    constexpr uint32_t only_array_type = 0x5ca1ab1fu;
    fake_type(KILN_TYPE_STRUCT, 8, nullptr, "test::OnlyArray", only_array_type, {{0, rewards}});
    const Key header_only = key("dd000002-1111-2222-3333-444444444444", only_array_type);
    std::string array_bytes(64, '\0');
    put_at<int32_t>(array_bytes, 0, 32);
    put_at<uint32_t>(array_bytes, 4, 1);
    array_bytes[36] = 'A';
    g_game[header_only] = {341, array_bytes};
    put(content, header_only, array_bytes, layout);
    put_at<int32_t>(game_bytes(header_only), 0, 40);
    game_bytes(header_only)[36] = 'X';
    mark = g_log.size();
    carry_poll();
    check(!carry_tracked(header_only) && logged(mark, "no longer", "layout") && served(header_only)[36] == 'A',
          "a structural-only word before the scalar range is checked and stops carrying");
    remove(content, header_only);

    // A small first resource leaves a budget that is not a multiple of the next resource's 64 KiB chunks.
    const Key tiny_budget = key("dd000003-1111-2222-3333-444444444444", kCarryType);
    const Key full_budget = key("dd000004-1111-2222-3333-444444444444", kCarryType);
    g_game[tiny_budget] = {342, std::string(8, 's')};
    g_game[full_budget] = {343, std::string(size_t{1} << 20, 'l')};
    put(content, tiny_budget, game_bytes(tiny_budget), layout);
    put(content, full_budget, game_bytes(full_budget), layout);
    g_fake_copied = 0;
    carry_poll();
    check(g_fake_copied <= (size_t{1} << 20), "a sparse final chunk never overshoots the 1 MiB pass budget (" + std::to_string(g_fake_copied) + ")");
    remove(content, tiny_budget);
    remove(content, full_budget);


    // 15. Re-review limits (the reviewer's reproducers, as written): a base read later is charged to the pass budget; a read's
    //     baseline is kept whatever number of words a carry changes before the put.
    std::puts("-- 15: a base read later, and baselines of any size");
    {  // (a block of its own: the reviewer's script adds the same lines again before the end)
        // An initially unreadable resource is based by carry_poll, outside its steady-state scan budget.
        const Key pending_limit = key("ee000001-1111-2222-3333-444444444444", kCarryType);
        g_game[pending_limit] = {350, std::string(size_t{2} << 20, 'A')};
        g_fake_copy_faults = true;
        put(content, pending_limit, game_bytes(pending_limit), layout);
        g_fake_copy_faults = false;
        g_fake_copied = 0;
        carry_poll();
        check(g_fake_copied <= (size_t{1} << 20), "a pass establishing a delayed base also respects the 1 MiB budget (" + std::to_string(g_fake_copied) + ")");
        remove(content, pending_limit);

        // A single valid resource can change more words in one pass than kMaxJournal retains.
        const Key journal_limit = key("ee000002-1111-2222-3333-444444444444", kCarryType);
        g_game[journal_limit] = {351, std::string(size_t{65537} * 8, 'A')};
        put(content, journal_limit, game_bytes(journal_limit), layout);
        std::string journal_composition = served(journal_limit);
        journal_composition[17] = 'K';
        for (size_t i = 0; i < game_bytes(journal_limit).size(); i += 8) game_bytes(journal_limit)[i] = 'B';
        carry_poll();
        put(quests, journal_limit, journal_composition, layout);
        game_bytes(journal_limit)[8] = 'C';
        carry_poll();
        check(served(journal_limit)[8] == 'C' && served(journal_limit)[17] == 'K',
              "journal exhaustion cannot reinstate the read-compose-put false claim");
        remove(quests, journal_limit);
        remove(content, journal_limit);
    }

    // A base read over passes: it completes, the read taken before it is extended, and a stale composition claims nothing.
    const Key late = key("ee000003-1111-2222-3333-444444444444", kCarryType);
    g_game[late] = {352, std::string(size_t{3} << 19, 'A')};  // 1.5 MiB: two passes
    g_fake_copy_faults = true;
    put(content, late, game_bytes(late), layout);
    g_fake_copy_faults = false;
    g_fake_copied = 0;
    carry_poll();
    check(g_fake_copied <= (size_t{1} << 20) && carry_status_json().find("\"based\":false") != std::string::npos,
          "a 1.5 MiB base: the first pass reads part of it (" + std::to_string(g_fake_copied) + " bytes)");
    g_fake_copied = 0;
    carry_poll();
    check(g_fake_copied <= (size_t{1} << 20) && carry_status_json().find("\"based\":false") == std::string::npos,
          "the next pass reads the rest and takes the base (" + std::to_string(g_fake_copied) + " bytes)");
    game_bytes(late)[8] = 'B';
    for (int i = 0; i < 4; ++i) carry_poll();
    check(served(late)[8] == 'B', "the based key is carried");
    remove(content, late);
    g_game.erase(late);

    // A read taken before a base, put after it (word 1 carried meanwhile): not a claim.
    const Key late2 = key("ee000004-1111-2222-3333-444444444444", kCarryType);
    g_game[late2] = {353, std::string(64, 'A')};
    g_fake_copy_faults = true;
    put(content, late2, game_bytes(late2), layout);
    g_fake_copy_faults = false;
    std::string late2_layer = served(late2);
    late2_layer[24] = 'K';
    carry_poll();  // the base
    game_bytes(late2)[8] = 'B';
    carry_poll();  // carried into the copy read (not read again here: a thread's next read of a key replaces its baseline)
    put(quests, late2, late2_layer, layout);
    check(served(late2)[8] == 'B' && served(late2)[24] == 'K', "a read taken before the base: its stale word takes the carried value");
    game_bytes(late2)[8] = 'C';
    carry_poll();
    check(served(late2)[8] == 'C' && served(late2)[24] == 'K', "and claims nothing (it follows the game's copy); the edit is Kiln's");
    remove(quests, late2);
    remove(content, late2);
    g_game.erase(late2);

    // 16. Reads kept: one per thread and key, gone when the thread ends; over a cap the oldest is lost and its put refused.
    std::puts("-- 16: open reads and their caps");
    const Key r1 = key("ee000005-1111-2222-3333-444444444444", kCarryType), r2 = key("ee000006-1111-2222-3333-444444444444", kCarryType),
              r3 = key("ee000007-1111-2222-3333-444444444444", kCarryType);
    g_game[r1] = {354, std::string(32, 'A')};
    g_game[r2] = {355, std::string(32, 'A')};
    g_game[r3] = {356, std::string(32, 'A')};
    put(content, r1, game_bytes(r1), layout);
    put(content, r2, game_bytes(r2), layout);
    put(content, r3, game_bytes(r3), layout);
    auto open_reads = [] {
        const std::string st = carry_status_json();
        const size_t at = st.find("\"openReads\":");
        return at == std::string::npos ? size_t{0} : static_cast<size_t>(std::strtoull(st.c_str() + at + 12, nullptr, 10));
    };
    const size_t reads_before = open_reads();
    std::thread([&] {
        (void)served(r1);
        (void)served(r2);
    }).join();
    check(open_reads() == reads_before, "a thread's reads go when it ends (" + std::to_string(open_reads()) + " open, " +
                                            std::to_string(reads_before) + " before)");
    const std::string r1_before = served(r1);  // this thread's read of r1
    std::string r1_layer = r1_before;
    r1_layer[16] = 'K';
    carry_test_caps(1, 0);
    mark = g_log.size();
    (void)served(r2);  // over a cap of one read: every older read is lost, r1's too
    carry_test_caps(0, 0);
    check(logged(mark, "no longer kept", "read(s) of served copies"), "over the cap the oldest reads are lost (logged)");
    mark = g_log.size();
    check(put(quests, r1, r1_layer, layout) == KILN_ERR_UNAVAILABLE && logged(mark, "refused", "ee000005") && served(r1) == r1_before,
          "a put composed over a lost read is refused, nothing published (logged)");
    check(put(quests, r1, r1_layer, layout) == KILN_OK && served(r1)[16] == 'K', "refused once: after a read the put goes through");
    remove(quests, r1);
    carry_test_caps(0, 1);  // a baseline cap below one baseline: every read is lost at once
    (void)served(r2);
    carry_test_caps(0, 0);
    std::string r2_layer = game_bytes(r2);
    r2_layer[8] = 'K';
    check(put(quests, r2, r2_layer, layout) == KILN_ERR_UNAVAILABLE, "over the baseline bytes cap: the same");
    check(carry_status_json().find("\"lostReads\":0") == std::string::npos, "status counts the lost reads");
    remove(content, r1);
    remove(content, r2);
    remove(content, r3);
    g_game.erase(r1), g_game.erase(r2), g_game.erase(r3);

    std::printf("%d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
