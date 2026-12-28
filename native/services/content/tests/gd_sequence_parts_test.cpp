// SPDX-License-Identifier: MIT
// kiln.content gamedata, host test: which parts of a sequence a document means. The content sync's state names a sequence's first part
// by the plain GUID (entry_key) and the others "<guid>#k"; in a data pack a plain GUID means every part. Read as a pack's, a state that
// changes the first part's events failed on a joined game at the second part, which has no such events, and a changed length landed there.
//  - a server's state changes the part it names, for a sequence of two parts, a clone of one, three parts, and a later part alone;
//  - the document that puts local changes back (matchServer) puts back the part it names;
//  - the same document as a data pack still means every part, with the errors it always had;
//  - the first part keeps its plain key for matchServer and uses the explicit selector to write on an older game.
// Over the real registries (gamedata_res.cpp, its own unit), walker, rules code and store, with made-up types and sequences.
// gd_sequence_parts_test.sh builds and runs it. No game, no Wine.
#include "../../../core/src/owners_internal.h"
#include "../gamedata_walk.cpp"
#include "../gamedata_packs.cpp"

#include <array>
#include <cstdarg>
#include <cstdio>
#include <set>

namespace kc {
Engine E{};
const KilnApi* g_api = nullptr;
bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<void*>(p), n);
    return true;
}
uintptr_t fail_write = 0;
size_t write_batch(std::vector<Write>& writes, uintptr_t* failed) {
    if (fail_write) {
        for (const Write& w : writes)
            if (w.addr == fail_write) {
                *failed = w.addr;
                fail_write = 0;
                return 0;
            }
    }
    for (const Write& w : writes) std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
    return writes.size();
}
bool patch_code_byte(uintptr_t, uint8_t, uint8_t) { return false; }
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
uint32_t fnv1a(const void* p, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 16777619u;
    return h;
}
std::string guid_text(const uint8_t g[16]) {
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[0], g[1], g[2], g[3], g[4], g[5], g[6],
                  g[7], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    if (s.size() != 36 || s[8] != '-' || s[13] != '-' || s[18] != '-' || s[23] != '-') return false;
    int n = 0;
    for (size_t i = 0; i < s.size() && n < 16; ++i) {
        if (s[i] == '-') continue;
        unsigned v = 0;
        if (std::sscanf(s.substr(i, 2).c_str(), "%2x", &v) != 1) return false;
        out[n++] = static_cast<uint8_t>(v);
        ++i;
    }
    return n == 16;
}
std::string ref_text(const uint8_t g[16]) { return guid_text(g); }
std::string read_blob_string(uintptr_t) { return {}; }
bool path_exists(const std::string&) { return false; }
std::string data_dir() { return "/nonexistent"; }
bool clones_registry_known(const uint8_t[16]) { return false; }
void logf(int, const char*, ...) {}
KilnContentValue decode(const Field& f, const uint8_t* b) {
    KilnContentValue v{};
    v.type = f.vt;
    uint64_t u = 0;
    std::memcpy(&u, b, std::min<size_t>(f.bytes, 8));
    v.i = static_cast<int64_t>(u);
    v.f = static_cast<double>(v.i);
    return v;
}
std::string show(const Field&, const KilnContentValue& v) { return std::to_string(v.i); }
bool encode(const Field& f, const KilnContentValue& v, uint8_t* bytes, std::string*) {
    const int64_t i = v.i;
    std::memcpy(bytes, &i, f.bytes);
    return true;
}
double as_double(const KilnContentValue& v) { return v.f; }
void* near_alloc(uintptr_t, size_t) { return nullptr; }
void* near_alloc_between(uintptr_t, uintptr_t, uintptr_t, size_t) { return nullptr; }
Registry no_items;
Registry& reg(uint32_t) { return no_items; }
const Entry* Registry::get(uint32_t) const { return nullptr; }
const Entry* Registry::lookup(const std::string&) const { return nullptr; }
const Field* Schema::find(const std::string&) const { return nullptr; }
bool nc_is_new(uint32_t, uint32_t) { return false; }
const KilnAssetsApi* assets_api() { return nullptr; }

namespace gd {
std::map<std::string, TType> types;  // by name; a type's hash is FNV-1a of it, as the game's
void buff_guid_note(const uint8_t[16]) {}
bool buff_guid(uint32_t, uint8_t[16]) { return false; }
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TType* type_hash(uint32_t h) {
    for (const auto& [_, t] : types)
        if (t.hash == h) return &t;
    return nullptr;
}
const TType* type_named(const std::string& n) {
    const auto it = types.find(n);
    return it == types.end() ? nullptr : &it->second;
}
const TField* TType::field(const std::string& n) const {
    for (const auto& f : fields)
        if (f.name == n) return &f;
    return nullptr;
}
uint64_t generation() { return 1; }
void gd_pack_add(KilnOwner, uint32_t, const gjson&, const std::string&, ApplyResult*) {
    after_changes();  // end of a definition batch
}
void clones_packs_begin() {}
void clones_packs_end() {}
gjson clones_export(uint32_t) { return gjson::array(); }
void buffs_sync() {}
}  // namespace gd
}  // namespace kc

namespace {
using namespace kc;
using namespace kc::gd;

int checks = 0;
std::vector<std::string> failures;
void check(bool ok, const std::string& why) {
    ++checks;
    if (!ok) failures.push_back(why);
}

// Two parts, as the game's dodge: the second is the short way out, with an event of a kind only. The three-part one's last part has
// more of the first's events than its second.
const std::string TWO = "11111111-1111-1111-1111-111111111111", CLONE = "22222222-2222-2222-2222-222222222222",
                  THREE = "33333333-3333-3333-3333-333333333333", ONE = "44444444-4444-4444-4444-444444444444";
constexpr KilnOwner PACK = 21, MOD = 31, SYNC = 41;

uintptr_t rec(const TType& t) { return reinterpret_cast<uintptr_t>(&t); }
TType& type(const std::string& name, uint32_t kind, uint32_t size, const TType* inner = nullptr) {
    TType& t = types[name];
    t.name = name, t.brief = name.substr(name.rfind(':') == std::string::npos ? 0 : name.rfind(':') + 1), t.kind = kind, t.size = size;
    t.hash = kc::fnv1a(name.data(), name.size()), t.inner_rec = inner ? rec(*inner) : 0;
    return t;
}

constexpr uint32_t PART = 16, EVENT = 16;  // {length, mask, events header}; {time, value}
std::vector<uint8_t> arena, pristine;
size_t used = 0;
template <class T>
void put_at(size_t at, T v) { std::memcpy(arena.data() + at, &v, sizeof v); }

using Events = std::vector<std::string>;  // their types, in order
const Events FULL = {"ApplyImpulseEvent", "ClearStateEvent", "ImpulseEvent", "ImpulseEvent", "SetAnimationEvent"}, SHORT = {"SetAnimationEvent"};

// One sequence's parts in the arena, their events behind them. Returns where the parts are.
uintptr_t sequence(const std::vector<Events>& parts) {
    const size_t at = used;
    used += parts.size() * PART;
    for (size_t k = 0; k < parts.size(); ++k) {
        const size_t part = at + k * PART, list = used, data = list + ((parts[k].size() * 12 + 7) & ~size_t(7));
        put_at<uint32_t>(part, static_cast<uint32_t>(100 + k)), put_at<uint32_t>(part + 4, 7);
        put_at<int32_t>(part + 8, static_cast<int32_t>(list - (part + 8))), put_at<uint32_t>(part + 12, static_cast<uint32_t>(parts[k].size()));
        for (size_t i = 0; i < parts[k].size(); ++i) {
            const size_t head = list + i * 12, body = data + i * EVENT;
            put_at<uint32_t>(head, type_named("keen::actor::" + parts[k][i])->hash);
            put_at<int32_t>(head + 4, static_cast<int32_t>(body - (head + 4))), put_at<uint32_t>(head + 8, EVENT);
            put_at<int64_t>(body, static_cast<int64_t>(i) * 1000), put_at<uint32_t>(body + 8, static_cast<uint32_t>(10 + i));
        }
        used = data + parts[k].size() * EVENT;
    }
    return reinterpret_cast<uintptr_t>(arena.data() + at);
}
// The game's own, as build_sections lists them: every part has a name of its own
void listed(const std::string& guid, const std::vector<std::string>& names, uintptr_t parts) {
    for (size_t k = 0; k < names.size(); ++k) {
        GEntry e;
        guid_parse(guid, e.guid);
        e.name = names[k], e.addr = parts + k * PART, e.sub = static_cast<int32_t>(k);
        e.id = kc::fnv1a(e.guid, 16) ^ (static_cast<uint32_t>(k) * 0x9E3779B1u);
        greg(KILN_GD_SEQUENCES).add(e);
    }
}

KilnResult KILN_CALL owner_id(KilnOwner owner, char* buf, size_t cap, size_t* len) {
    const char* id = owner == MOD ? "mod:content-sync" : "content-sync";
    *len = std::strlen(id);
    if (cap <= *len) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, id, *len + 1);
    return KILN_OK;
}

const void* KILN_CALL service(KilnStr name, uint32_t min_version) {
    static const KilnOwnersInternalApi owners{{sizeof(KilnOwnersInternalApi), 3}, nullptr, nullptr, owner_id,
                                              [](KilnOwner o) -> uint32_t { return o == SYNC || o == MOD; }};
    return std::string(name.ptr, name.len) == KILN_OWNERS_INTERNAL_SERVICE && min_version <= 3 ? &owners : nullptr;
}

void setup() {
    static KilnApi core{};
    core.service = service;
    g_api = &core;
    const uintptr_t u32 = rec(type("keen::uint32", K_U32, 4)), s64 = rec(type("keen::sint64", K_S64, 8)), time = rec(type("keen::Time", K_STRUCT, 8));
    types["keen::Time"].fields = {{"value", s64, 0}};
    type("variant", K_BLOBVAR, 12);
    const uintptr_t events = rec(type("events", K_BLOBARRAY, 8, &types["variant"]));
    for (const char* name : {"ApplyImpulseEvent", "ClearStateEvent", "ImpulseEvent", "SetAnimationEvent"})
        type(std::string("keen::actor::") + name, K_STRUCT, EVENT).fields = {{"time", time, 0}, {"value", u32, 8}};
    type("keen::actor::ActorSubSequenceResource", K_STRUCT, PART).fields = {{"length", u32, 0}, {"mask", u32, 4}, {"events", events, 8}};
    arena.assign(1 << 14, 0);
    GRegistry& S = greg(KILN_GD_SEQUENCES);
    S.clear();
    S.section = KILN_GD_SEQUENCES, S.label = "sequences", S.qtype = "keen::actor::ActorSubSequenceResource", S.type = &types["keen::actor::ActorSubSequenceResource"];
    S.available = S.read = true;
    listed(TWO, {"Dodge", "Dodge_End"}, sequence({FULL, SHORT}));
    listed(THREE, {"Spin", "Spin_Loop", "Spin_End"}, sequence({FULL, SHORT, {"ImpulseEvent", "SetAnimationEvent"}}));
    listed(ONE, {"Smash"}, sequence({FULL}));
    uint8_t g[16];
    guid_parse(CLONE, g);
    sequence_clone_entries(S, g, "mod.throw", sequence({FULL, SHORT}), 2, PART);
    pristine = arena;
    set_owner_label(PACK, "pack a"), set_owner_label(MOD, "mod c"), set_owner_label(SYNC, "server sync");
}

const GEntry& entry(const std::string& name) { return *greg(KILN_GD_SEQUENCES).lookup(name); }
uint32_t value(const std::string& name, const std::string& path) {
    std::vector<Resolved> rs;
    std::string err;
    uint32_t v = 0;
    if (resolve(Root::Plain, root_of(KILN_GD_SEQUENCES, entry(name)), path, &rs, &err) && rs.size() == 1) std::memcpy(&v, reinterpret_cast<void*>(rs[0].node.addr), 4);
    return v;
}
// The part is as the game has it, its events' values too
bool untouched(const std::string& name) {
    const uint8_t* at = reinterpret_cast<const uint8_t*>(entry(name).addr);
    const size_t off = static_cast<size_t>(at - arena.data());
    if (std::memcmp(at, pristine.data() + off, PART) != 0) return false;
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, at + 8, 4), std::memcpy(&n, at + 12, 4);
    const size_t list = off + 8 + static_cast<size_t>(rel), size = ((n * 12 + 7) & ~size_t(7)) + n * EVENT;
    return std::memcmp(arena.data() + list, pristine.data() + list, size) == 0;
}

ApplyResult apply(KilnOwner owner, const gjson& doc, const std::string& source) {
    ApplyResult out;
    gd_pack_sections(owner, owner == PACK ? (1ull << 44) | (1ull << 32) : sync_seq_base(owner, source), doc, source, &out);
    return out;
}
void off(KilnOwner owner) {
    {
        std::lock_guard lock(store_mutex());
        store_drop_owner(owner);
    }
    gd_owner_gone(owner);
}
std::string text(const std::vector<std::string>& lines) {
    std::string all;
    for (const std::string& l : lines) all += " [" + l + "]";
    return all.empty() ? " none" : all;
}
void clean() {
    off(PACK), off(MOD), off(SYNC);
    check(arena == pristine, "everything taken off: the game's own data again");
}

// What a host's mod changes, and the state the host sends for it (its own changes off again)
gjson state_of(const gjson& sections) {
    const ApplyResult r = apply(MOD, gjson{{"sequences", sections}}, "mod c");
    check(r.errors.empty() && r.warnings.empty(), "the host's own changes:" + text(r.errors) + text(r.warnings));
    gjson doc = gjson::object();
    gd_export(doc, KILN_CONTENT_EXPORT_GAMEDATA);
    off(MOD);
    return doc;
}
const gjson FIRST = {{"length", 250}, {"events[ApplyImpulseEvent#0].value", 60}, {"events[ClearStateEvent#0].value", 61},
                     {"events[ImpulseEvent#0].value", 62}, {"events[ImpulseEvent#1].value", 63}};
bool first_is_there(const std::string& name) {
    bool ok = true;
    for (const auto& [path, v] : FIRST.items()) ok = ok && value(name, path) == v.get<uint32_t>();
    return ok;
}

// ================================================================================================================
void a_joined_game_changes_the_part_it_is_told() {
    for (const auto& [name, guid, rest] : std::vector<std::tuple<std::string, std::string, std::vector<std::string>>>{
             {"Dodge", TWO, {"Dodge_End"}}, {"mod.throw", CLONE, {"mod.throw#1"}}, {"Spin", THREE, {"Spin_Loop", "Spin_End"}}, {"Smash", ONE, {}}}) {
        const gjson state = state_of({{name, FIRST}});
        check(state["sequences"].contains(guid) && state["sequences"].size() == 1, name + ": the state names the first part by the plain GUID, as before: " + state.dump());
        for (const char* source : {"server sync", "sync round-trip: same state"}) {
            const ApplyResult r = apply(SYNC, state, source);
            check(r.errors.empty() && r.warnings.empty(), name + ", " + source + ": no error:" + text(r.errors) + text(r.warnings));
            check(first_is_there(name), name + ", " + source + ": its first part has the server's values");
            for (const std::string& other : rest) check(untouched(other), other + ", " + source + ": the state does not name it, so it stays the game's");
            gjson again = gjson::object();
            gd_export(again, KILN_CONTENT_EXPORT_GAMEDATA);
            check(again == state, name + ", " + source + ": the state applied is the state exported");
            off(SYNC);
        }
        clean();
    }
}

void a_later_part_alone() {
    const gjson state = state_of({{"Dodge_End", {{"length", 300}, {"events[SetAnimationEvent#0].value", 70}}}});
    check(state["sequences"].contains(TWO + "#1") && state["sequences"].size() == 1, "the second part is <guid>#1: " + state.dump());
    check(!state["sequences"][TWO + "#1"].contains("@parts"), "a later part already names just one part");
    const ApplyResult r = apply(SYNC, state, "server sync");
    check(r.errors.empty(), "a change of the second part:" + text(r.errors));
    check(value("Dodge_End", "length") == 300 && value("Dodge_End", "events[SetAnimationEvent#0].value") == 70 && untouched("Dodge"), "the second part, and only it");
    clean();
}

void both_parts_each_their_own() {
    const gjson state = state_of({{"Dodge", FIRST}, {"Dodge_End", {{"length", 300}}}});
    for (const bool turned : {false, true}) {  // in either order of the two in the document
        gjson doc = {{"sequences", gjson::object()}};
        for (const std::string& key : turned ? std::vector<std::string>{TWO + "#1", TWO} : std::vector<std::string>{TWO, TWO + "#1"}) doc["sequences"][key] = state["sequences"][key];
        const ApplyResult r = apply(SYNC, doc, "server sync");
        check(r.errors.empty() && first_is_there("Dodge") && value("Dodge_End", "length") == 300, "both parts changed: each has its own values:" + text(r.errors));
        off(SYNC);
    }
    clean();
}

// matchServer: what only this game's own mods changed goes back to the game's, the part that is named
void put_back() {
    const ApplyResult mine = apply(MOD, gjson{{"sequences", {{"Dodge", FIRST}, {"Dodge_End", {{"length", 300}}}}}}, "mod c");
    check(mine.errors.empty(), "this game's own changes:" + text(mine.errors));
    gjson back = gjson::object();
    for (const auto& [path, _] : FIRST.items()) back[path] = {{"mul", 1}};
    const ApplyResult r = apply(SYNC, gjson{{"sequences", {{TWO, back}}}}, kSyncPutBack);
    check(r.errors.empty() && r.warnings.empty(), "putting the first part back:" + text(r.errors) + text(r.warnings));
    check(untouched("Dodge"), "the first part is the game's again");
    check(value("Dodge_End", "length") == 300, "the second part, which the document does not name, keeps its value: " + std::to_string(value("Dodge_End", "length")));
    off(SYNC);
    check(first_is_there("Dodge") && value("Dodge_End", "length") == 300, "leaving restores both of this game's parts");
    for (const auto length : {175, 175, 195}) {  // join again, reconnect, then reload with a different value
        const auto applied = apply(SYNC, gjson{{"sequences", {{TWO, {{"length", length}}}, {TWO + "#1", {{"length", 200}}}}}}, "server sync");
        check(applied.errors.empty() && value("Dodge", "length") == static_cast<uint32_t>(length) && value("Dodge_End", "length") == 200,
              "the replacement state wins on each part");
        off(SYNC);
        check(first_is_there("Dodge") && value("Dodge_End", "length") == 300, "taking the replacement off restores both parts");
    }
    clean();
}

// A mod author's pack: a plain GUID means every part, as documented. This is also how an older game reads a server's state.
void a_pack_still_means_every_part() {
    const std::vector<std::string> lacks = {"sequences Dodge_End: events: no ApplyImpulseEvent #0 (0 of that type)", "sequences Dodge_End: events: no ClearStateEvent #0 (0 of that type)",
                                            "sequences Dodge_End: events: no ImpulseEvent #0 (0 of that type)", "sequences Dodge_End: events: no ImpulseEvent #1 (0 of that type)"};
    ApplyResult r = apply(PACK, gjson{{"sequences", {{TWO, FIRST}}}}, "a/content/rules.json");
    check(first_is_there("Dodge") && value("Dodge_End", "length") == 250, "a pack's plain GUID changes both parts");
    check(r.errors == lacks, "and says what the second part lacks:" + text(r.errors));
    off(PACK);
    r = apply(PACK, gjson{{"sequences", {{TWO, {{"length", 9}}}, {THREE + "#2", {{"length", 8}}}, {"mod.*", {{"mask", 5}}}}}}, "a/content/rules.json");
    check(r.errors.empty() && value("Dodge", "length") == 9 && value("Dodge_End", "length") == 9, "every part of the GUID:" + text(r.errors));
    check(value("Spin_End", "length") == 8 && untouched("Spin") && untouched("Spin_Loop"), "<guid>#k: that part");
    check(value("mod.throw", "mask") == 5 && value("mod.throw#1", "mask") == 5, "a glob: every name it fits");
    off(PACK);
    r = apply(MOD, gjson{{"sequences", {{TWO, {{"length", 9}}}}}}, "mod c");  // Content.Apply of a mod's code
    check(r.errors.empty() && value("Dodge_End", "length") == 9, "a document a mod's code applies: every part too");
    clean();
}

// A native caller can give an owner any report label. Even one called content-sync is not the managed sync owner.
void a_label_alone_is_not_sync() {
    for (const auto owner : {MOD, KilnOwner{32}}) {
        set_owner_label(owner, "server sync");
        const auto r = apply(owner, gjson{{"sequences", {{TWO, {{"length", 123}}}}}}, "server sync");
        check(r.errors.empty() && value("Dodge", "length") == 123 && value("Dodge_End", "length") == 123,
              "a report label cannot change a mod's plain GUID");
        off(owner);
    }
    set_owner_label(PACK, "pack a"), set_owner_label(MOD, "mod c");
    const auto r = apply(SYNC, gjson{{"sequences", {{"mod.*", {{"mask", 2}}}}}}, "server sync");
    check(r.errors.empty() && value("mod.throw", "mask") == 2 && value("mod.throw#1", "mask") == 2, "a glob is not a plain GUID");
    clean();
}

// The real store clears a failed write from its queue. A last flush at the end of the document cannot see it again.
void failed_writes_reach_the_answer() {
    for (const bool adding : {false, true}) {
        uint32_t item = 20, newer = 30;
        const uintptr_t addr = reinterpret_cast<uintptr_t>(&item);
        const auto doc = gjson{{"sequences", {{"add", gjson::array()}, {TWO, {{"length", 150}}}}}};
        const auto before = store_failed_flush_revision();
        store_put(SYNC, kSyncSeq, KILN_CONTENT_ITEMS, 1, 0, -1, addr, 4, reinterpret_cast<const uint8_t*>(&newer), "server sync");
        fail_write = addr;
        ApplyResult r;
        if (adding) gd_pack_adds(SYNC, kSyncSeq, doc, "server sync", &r);
        gd_pack_sections(SYNC, kSyncSeq, doc, "server sync", &r);
        std::string err;
        store_flush(&err);
        check(err.empty() && item == 20 && store_failed_flush_revision() == before + 1, "the earlier write failed, the final flush succeeded");
        check(!r.errors.empty(), adding ? "a failed write in the add list must reach the answer" : "a failed item write before the sequence must reach the answer");
        clean();
    }
    fail_write = entry("Dodge").addr;
    const auto r = apply(SYNC, gjson{{"sequences", {{TWO, {{"length", 150}}}}}}, "server sync");
    check(untouched("Dodge") && r.applied == 1 && !r.errors.empty(), "a counted field whose write failed must reach the answer");
    clean();
    check(apply(SYNC, gjson{{"sequences", {{TWO, {{"length", 130}}}}}}, kSyncPutBack).errors.empty(), "the next document does not inherit the failure");
    clean();
}

// Even a length-only change needs the old game's selector confined to part zero.
void what_an_older_game_reports() {
    for (const auto& [name, guid, count] : std::vector<std::tuple<std::string, std::string, size_t>>{
             {"Dodge", TWO, 2}, {"mod.throw", CLONE, 2}, {"Spin", THREE, 3}, {"Smash", ONE, 1}}) {
        for (const auto& changes : {FIRST, gjson{{"length", 250}}}) {
            const gjson state = state_of({{name, changes}});
            const auto& rule = state.at("sequences").at(guid);
            check(rule.value("@parts", 1u) == count, name + ": the export marks the first part of a multi-part move");
            // The wire form from SequenceParts.cs. PACK takes the old game's path through the real selector and rule code.
            auto sent = state;
            auto& seq = sent["sequences"];
            seq[guid].erase("@parts");
            if (count > 1) {
                auto first = seq[guid];
                seq[guid]["@where"] = {{"length", gjson::array()}};
                seq[guid + "#0"] = std::move(first);
            }
            for (const auto who : {PACK, SYNC}) {
                const ApplyResult r = apply(who, sent, "server sync");
                check(r.errors.empty() && r.applied == changes.size(), name + ": one write per field:" + text(r.errors));
                check(value(name, "length") == 250 && (changes.size() == 1 || first_is_there(name)), name + ": first part applied");
                for (size_t i = 1; i < count; ++i) check(untouched(guid + "#" + std::to_string(i)), name + ": later part stayed original");
                gjson again = gjson::object();
                gd_export(again, KILN_CONTENT_EXPORT_GAMEDATA);
                check(again == state, name + ": applying the two selectors preserves the exported state");
                off(who);
            }
            clean();
        }
    }
}

}  // namespace

int main() {
    host_is_server = false;
    setup();
    const std::pair<const char*, void (*)()> all[] = {{"a joined game changes the part it is told", a_joined_game_changes_the_part_it_is_told},
                                                     {"a later part alone", a_later_part_alone},
                                                     {"both parts, each their own", both_parts_each_their_own},
                                                     {"put back", put_back},
                                                     {"a pack still means every part", a_pack_still_means_every_part},
                                                     {"a label alone is not sync", a_label_alone_is_not_sync},
                                                     {"failed writes reach the answer", failed_writes_reach_the_answer},
                                                     {"what an older game reports", what_an_older_game_reports}};
    for (const auto& [name, fn] : all) {
        const size_t before = failures.size();
        fn();
        for (size_t i = before; i < failures.size(); ++i) std::printf("FAIL [%s] %s\n", name, failures[i].c_str());
    }
    std::printf("gd-sequence-parts-test: %d checks, %zu failures\n", checks, failures.size());
    return failures.empty() ? 0 : 1;
}
