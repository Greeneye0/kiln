// SPDX-License-Identifier: MIT
// kiln.content, host test: the localTexts binder (../localtexts_gate.cpp) under the real Gate core
// (core/src/services/gate_core.cpp), over a fake kiln.types (client 26430625's reflected layout, the one localtexts_test.cpp's
// bytes use) and a fake kiln.assets (the LocaTagCollectionResource and one text blob per language). localtexts_test.cpp covers
// the table rules and pages of localtexts.h; this covers what a mod's Gate reads answer: languages, shipped, count, pages and
// texts with the language and page in the key, the largest single-row page (a row of 65,533 bytes) whole through the Gate's
// 64 KiB list read, a row one byte longer left out, the refusals (a language the game does not ship, a page past the last, a key
// that is no language, the collection or a blob not readable yet and read again after 5 s, a blob that is no table, a dedicated
// server), and that the fields' unproven state refuses no read and only names the refusal of a write or a hold (the same writes
// and holds are refused gate:read_only once mapped, except a server's write gets gate:client_owned). It proves nothing about
// the game's own tables, a game client or the HUD: no game runs here. localtexts_gate_test.sh builds and runs it.
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "../../../core/tests/gate_test_support.h"

// the binder's clock (a failed read is tried again after 5 s): the test moves it
inline unsigned long long g_ticks = 1'000'000;
inline unsigned long long GetTickCount64() { return g_ticks; }

#include "../localtexts_gate.cpp"

namespace kc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
std::vector<std::string> g_log;
void logf(int, const char* fmt, ...) {
    char b[512];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(b, sizeof b, fmt, a);
    va_end(a);
    g_log.emplace_back(b);
}
}  // namespace kc

using gt::check;
using gt::ks;
using kiln::gate::Gate;
using nlohmann::json;
namespace lt = kc::localtexts;

namespace {

// ---- the game's data: the collection resource and one blob per language (client 26430625's layout) ----

void put32(std::vector<uint8_t>& b, size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); }

struct Row {
    uint32_t tag;
    std::string text;
    uint32_t len_override = 0;  // a length past the blob
};

// a BlobArray of 24-byte LocaTagResource rows at 0, the texts after the rows (localtexts_test.cpp's blob)
std::vector<uint8_t> blob(const std::vector<Row>& rows) {
    const size_t start = 8, texts = start + 24 * rows.size();
    size_t total = texts;
    for (const Row& r : rows) total += r.text.size();
    std::vector<uint8_t> b(total, 0);
    put32(b, 0, static_cast<uint32_t>(start));
    put32(b, 4, static_cast<uint32_t>(rows.size()));
    size_t at = texts;
    for (size_t i = 0; i < rows.size(); ++i) {
        const size_t r = start + 24 * i;
        put32(b, r, rows[i].tag);
        put32(b, r + 4, static_cast<uint32_t>(at - (r + 4)));
        put32(b, r + 8, rows[i].len_override ? rows[i].len_override : static_cast<uint32_t>(rows[i].text.size()));
        std::memcpy(b.data() + at, rows[i].text.data(), rows[i].text.size());
        at += rows[i].text.size();
    }
    return b;
}

struct Lang {
    int64_t value;       // its keen::LanguageId value
    uint32_t id;         // the blob's hash0 (how the fake finds it)
    std::vector<uint8_t> bytes;
    bool resident = true;  // false: blob_read_resident answers NOT_FOUND (the game has not opened its content index)
};

struct Game {
    std::vector<Lang> langs;
    bool collection_listed = true;  // false: resource_list knows no collection yet
    int resource_reads = 0, blob_reads = 0;
    std::vector<uint8_t> collection() const {
        std::vector<uint8_t> c(0x20 + 8 + langs.size() * 40, 0);
        put32(c, 0x20, 8);
        put32(c, 0x24, static_cast<uint32_t>(langs.size()));
        for (size_t i = 0; i < langs.size(); ++i) {
            const size_t e = 0x28 + 40 * i;
            put32(c, e, static_cast<uint32_t>(langs[i].value));
            KilnContentHash h{static_cast<uint32_t>(langs[i].bytes.size()), langs[i].id, 0, 0};
            std::memcpy(c.data() + e + 8, &h, sizeof h);
        }
        return c;
    }
};
Game g_game;

// ---- kiln.types: the four reflected types the binder reads ----

struct FakeType {
    const char* name;
    uint32_t size, hash;
    std::vector<std::pair<const char*, uint64_t>> fields;  // struct: name -> offset
    std::vector<std::pair<const char*, int64_t>> values;   // enum: name -> value
};
FakeType kCollection{"keen::LocaTagCollectionResource", 0x28, 0x5eed0001u, {{"languages", 0x20}}, {}};
FakeType kLanguage{"keen::LocaTagCollectionResourceLanguage", 40, 0x5eed0002u, {{"language", 0}, {"data", 8}}, {}};
FakeType kTag{"keen::LocaTagResource", 24, 0x5eed0003u, {{"id", 0}, {"text", 4}}, {}};
// "Fr_Fr" (6) is a name the game has, but no table ships it; value 8 ships a table but has no name: left out
FakeType kLanguageId{"keen::LanguageId", 4, 0x5eed0004u, {}, {{"En_Us", 0}, {"De_De", 2}, {"Pt_Br", 4}, {"Xx_Bad", 5}, {"Fr_Fr", 6}}};
FakeType* const kTypes[] = {&kCollection, &kLanguage, &kTag, &kLanguageId};

const FakeType* ft(const KilnType* t) { return reinterpret_cast<const FakeType*>(t); }
const KilnType* KILN_CALL type_by_name(KilnStr name) {
    for (FakeType* t : kTypes)
        if (std::string_view(name.ptr, name.len) == t->name) return reinterpret_cast<const KilnType*>(t);
    return nullptr;
}
KilnResult KILN_CALL type_info(const KilnType* type, KilnTypeInfo* out) {
    if (!type || !out) return KILN_ERR_INVALID_ARGUMENT;
    const FakeType* t = ft(type);
    out->type_size = t->size;
    out->hash = t->hash;
    out->field_count = static_cast<uint32_t>(t->values.empty() ? t->fields.size() : t->values.size());
    out->inner = nullptr;
    return KILN_OK;
}
KilnResult KILN_CALL type_field(const KilnType* type, uint32_t i, KilnTypeField* out) {
    const FakeType* t = ft(type);
    if (i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
    out->name = ks(t->fields[i].first);
    out->offset = t->fields[i].second;
    return KILN_OK;
}
KilnResult KILN_CALL type_enum(const KilnType* type, uint32_t i, KilnStr* name, int64_t* value) {
    const FakeType* t = ft(type);
    if (i >= t->values.size()) return KILN_ERR_NOT_FOUND;
    *name = ks(t->values[i].first);
    *value = t->values[i].second;
    return KILN_OK;
}

// ---- kiln.assets: the collection resource and the blobs ----

KilnResult KILN_CALL resource_list(uint32_t type, KilnAssetKey* out, size_t cap, size_t* count) {
    const size_t n = type == kCollection.hash && g_game.collection_listed ? 1 : 0;
    if (count) *count = n;
    if (n && (!out || cap < n)) return KILN_ERR_BUFFER_TOO_SMALL;
    if (n) *out = KilnAssetKey{{0x10, 0x20}, type, 0};
    return KILN_OK;
}
KilnResult KILN_CALL resource_read(const KilnAssetKey* key, void* buf, size_t cap, size_t* len) {
    if (!key || key->type != kCollection.hash) return KILN_ERR_NOT_FOUND;
    const std::vector<uint8_t> c = g_game.collection();
    *len = c.size();
    if (!buf || cap < c.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    ++g_game.resource_reads;
    std::memcpy(buf, c.data(), c.size());
    return KILN_OK;
}
KilnResult KILN_CALL blob_read_resident(const KilnContentHash* h, void* buf, size_t cap, size_t* len) {
    for (const Lang& l : g_game.langs)
        if (l.id == h->hash0) {
            if (!l.resident) return KILN_ERR_NOT_FOUND;
            *len = l.bytes.size();
            if (cap < l.bytes.size()) return KILN_ERR_BUFFER_TOO_SMALL;
            ++g_game.blob_reads;
            std::memcpy(buf, l.bytes.data(), l.bytes.size());
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}

// ---- kiln.internal.gate (register_kind only) over the real core; the process's side ----

Gate* g_gate = nullptr;
uint32_t g_side = KILN_SIDE_CLIENT;
uint32_t g_kind = 0, g_first = 0;
KilnResult KILN_CALL register_kind(KilnOwner service, const KilnGateKindDesc* d, uint32_t* kind, uint32_t* first) {
    const KilnResult rc = g_gate->register_kind(service, d, kind, first);
    if (rc == KILN_OK) g_kind = *kind, g_first = *first;
    return rc;
}

KilnTypesApi g_types_api{};
KilnAssetsApi g_assets_api{};
KilnGateInternalApi g_internal{};
const void* KILN_CALL service(KilnStr name, uint32_t) {
    const std::string_view n(name.ptr, name.len);
    if (n == KILN_TYPES_SERVICE) return &g_types_api;
    if (n == KILN_ASSETS_SERVICE) return &g_assets_api;
    if (n == KILN_GATE_INTERNAL_SERVICE) return &g_internal;
    return nullptr;
}
uint32_t KILN_CALL side() { return g_side; }
KilnApi g_kiln{};

// A fresh process: a Gate of `side_`, the binder attached to it, nothing of the binder's read yet.
struct Fixture {
    gt::Core core;
    std::unique_ptr<Gate> g;
    KilnOwner mod = 0;
    explicit Fixture(uint32_t side_ = KILN_SIDE_CLIENT) {
        g_side = side_;
        core.side = side_;
        // Leave world_thread unset. GameTextStore reads on a worker, even with no client world in the menu.
        // Only KILN_GATE_KIND_READ_ANY_THREAD should let both lists and scalars through.
        core.worlds[KILN_WORLD_SERVER] = side_ == KILN_SIDE_SERVER;
        g = std::make_unique<Gate>(core.env());
        core.gate = g.get();
        g_gate = g.get();
        g_types_api = KilnTypesApi{};
        g_types_api.header = KilnServiceHeader{sizeof(KilnTypesApi), KILN_TYPES_VERSION};
        g_types_api.type_by_name = &type_by_name;
        g_types_api.type_info = &type_info;
        g_types_api.type_field = &type_field;
        g_types_api.type_enum = &type_enum;
        g_assets_api = KilnAssetsApi{};
        g_assets_api.header = KilnServiceHeader{sizeof(KilnAssetsApi), KILN_ASSETS_VERSION};
        g_assets_api.resource_list = &resource_list;
        g_assets_api.resource_read = &resource_read;
        g_assets_api.blob_read_resident = &blob_read_resident;
        g_internal = KilnGateInternalApi{};
        g_internal.header = KilnServiceHeader{sizeof(KilnGateInternalApi), KILN_GATE_INTERNAL_VERSION};
        g_internal.kind_desc_size = sizeof(KilnGateKindDesc);
        g_internal.register_kind = &register_kind;
        g_kiln = KilnApi{};
        g_kiln.size = sizeof(KilnApi);
        g_kiln.service = &service;
        g_kiln.side = &side;
        kc::g_api = &g_kiln;
        kc::g_owner = core.make("service:kiln-content");
        // the binder's process-wide state, as at a start (this test's processes share one)
        lt::g_collection.reset();
        lt::g_collection_failed_at = 0;
        lt::g_tables.clear();
        lt::g_keys.clear();
        lt::g_warned = false;
        kc::g_log.clear();
        g_kind = g_first = 0;
        lt::attach();
        mod = core.make("mod:reader");
    }
    ~Fixture() { kc::g_api = nullptr; }

    // what a mod's read gives: the rc, and the value's text (Gate::read_json: a list as JSON, a scalar as its text)
    KilnResult read(const std::string& ref, std::string* text = nullptr) {
        std::string buf(70 * 1024, '\0');
        size_t len = 0;
        const KilnResult rc = g->read_json(mod, ks(ref), buf.data(), buf.size(), &len);
        if (text) *text = rc == KILN_OK ? buf.substr(0, len) : std::string();
        return rc;
    }
    std::string value(const std::string& ref) {
        std::string t;
        const auto rc = read(ref, &t);
        return rc == KILN_OK ? t : "<rc " + std::to_string(rc) + ">";
    }
    KilnGateResult write(const std::string& ref, KilnContentValue v, const char* json_ops = nullptr) {
        KilnGateWrite w{};
        w.size = sizeof w;
        w.kind = KILN_GATE_ONCE;
        w.op = KILN_GATE_OP_SET;
        w.ref = ks(ref);
        w.value = v;
        if (json_ops) w.json = ks(json_ops);
        uint64_t t = 0;
        g->write(mod, &w, &t);
        return gt::res(*g, t);
    }
    KilnGateResult hold(const std::string& ref, KilnContentValue v, KilnResult* rc_out) {
        KilnGateHold h{};
        h.size = sizeof h;
        h.kind = KILN_GATE_PIN;
        h.ref = ks(ref);
        h.lo = v;
        KilnHandle out = 0;
        uint64_t t = 0;
        *rc_out = g->hold(mod, &h, &out, &t);
        return gt::res(*g, t);
    }
    std::string catalog_reason(const std::string& ref, uint32_t* mapping) {
        KilnGateField f{};
        f.size = sizeof f;
        KilnGateKey k{};
        if (g->resolve(ks(ref), &f, &k) != KILN_OK) return "<unresolved>";
        *mapping = f.mapping;
        return f.reason;
    }
};

bool starts(const std::string& s, const std::string& p) { return s.rfind(p, 0) == 0; }
size_t row_size(uint32_t tag, const std::string& text) { return lt::row_json(tag, text).size(); }
// a text of 'a's whose row is exactly `bytes` of JSON
std::string text_for_row(uint32_t tag, size_t bytes) { return std::string(bytes - row_size(tag, ""), 'a'); }

// de-de: small rows, a tag 0 row, a repeated tag, a row of exactly 65,533 bytes (alone on its page: 65,535 with the brackets,
// what one Gate read of 64 KiB carries), one of 65,534 (left out), a text longer than 64 KiB (left out), a text the escaping
// makes too long (left out), a byte that is not UTF-8, then the next page's row
std::vector<Row> german() {
    std::string nul = "Holz";
    nul.push_back('\0');
    nul.push_back('\0');
    return {{1, "<b>Schwert</b>"},
            {0, "kein Tag"},
            {2, nul},
            {1, "Schwert II"},
            {3, text_for_row(3, 65533)},
            {4, text_for_row(4, 65534)},
            {5, std::string(lt::kMaxTextBytes + 1, 'x')},
            {6, std::string(lt::kMaxPage / 2, '"')},
            {7, std::string("a\xff" "b")},
            {8, "danach"}};
}

void reset_game() {
    g_game = Game{};
    // Collection order differs from both numeric and alphabetical order.
    g_game.langs.push_back({4, 0xb2, blob({{9, "Toras"}}), false});  // pt-br: not readable yet
    g_game.langs.push_back({2, 0xde, blob(german()), true});     // de-de
    g_game.langs.push_back({8, 0x88, blob({{9, "?"}}), true});   // a value without a LanguageId name: left out
    g_game.langs.push_back({0, 0xe0, blob({}), true});           // en-us: an empty table
}

void test_reads() {
    reset_game();
    Fixture f;
    check(g_kind != 0 && g_first != 0, "the binder registers localTexts with the Gate (kind " + std::to_string(g_kind) + ")");

    // languages: the shipped ones with a name, in the game's order, under any key (a language the game does not ship too)
    const auto languages = f.value("localTexts[en-us].languages");
    check(languages == R"(["pt-br","de-de","en-us"])", "languages: in collection order in the menu (" + languages + ")");
    f.core.worlds[KILN_WORLD_CLIENT] = true;  // joined client, no server world here
    check(f.value("localTexts[fr-fr].languages") == languages && f.value("localTexts[de-de:5].languages") == languages,
          "languages: the same under every key on a joined client");
    // shipped
    check(f.value("localTexts[de-de].shipped") == "true" && f.value("localTexts[pt-br].shipped") == "true", "shipped: true for a shipped language");
    check(f.value("localTexts[fr-fr].shipped") == "false", "shipped: false for a language the game names but ships no table of");

    // count, pages, texts of de-de
    check(g_game.blob_reads == 0, "languages and shipped need no text blob");
    check(f.value("localTexts[de-de].count") == "6", "count: the rows the pages serve (a repeated tag twice; tag 0 and left-out texts not)");
    check(f.value("localTexts[de-de].pages") == "3", "pages: 3");
    std::string p0, p1, p2;
    check(f.read("localTexts[de-de].texts", &p0) == KILN_OK &&
              p0 == R"([{"tag":1,"text":"<b>Schwert</b>"},{"tag":2,"text":"Holz"},{"tag":1,"text":"Schwert II"}])",
          "texts: page 0 keeps the markup and both rows of a repeated tag in table order");
    check(f.value("localTexts[de-de:0].texts") == p0, "texts: :0 is page 0");
    const auto rc = f.read("localTexts[de-de:1].texts", &p1);
    check(rc == KILN_OK && p1.size() == 65535 && p1 == R"([{"tag":3,"text":")" + text_for_row(3, 65533) + R"("}])",
          "texts: the 65,533-byte row alone on page 1, all 65,535 bytes through the Gate's 64 KiB read (" + std::to_string(p1.size()) + ")");
    check(f.read("localTexts[de-de:2].texts", &p2) == KILN_OK &&
              p2 == R"([{"tag":7,"text":"a)" "\xef\xbf\xbd" R"(b"},{"tag":8,"text":"danach"}])",
          "texts: page 2 keeps the rows after the omitted texts in order");
    std::map<uint32_t, std::string> rows;
    size_t n = 0;
    for (const std::string& p : {p0, p1, p2})
        for (const auto& r : json::parse(p, nullptr, false)) {  // a page that did not read is no list: no rows
            if (!r.is_object()) continue;
            rows[r["tag"].get<uint32_t>()] = r["text"].get<std::string>();
            ++n;
        }
    check(n == 6, "every row once across the pages (" + std::to_string(n) + " = count)");
    check(rows.size() == 5 && rows[1] == "Schwert II" && rows[2] == "Holz" && rows[3].size() == text_for_row(3, 65533).size() &&
              rows[7] == "a\xef\xbf\xbd" "b" && rows[8] == "danach",
          "the rows: the later of a repeated tag, trailing NULs off, the largest row whole, U+FFFD for a byte that is not UTF-8");
    check(!rows.count(0) && !rows.count(4) && !rows.count(5) && !rows.count(6),
          "left out: tag 0, the 65,534-byte row, the text past 64 KiB, the text the escaping makes too long");
    check(p0.size() <= lt::kPageBudget && p2.size() <= lt::kPageBudget, "pages without an oversized row stay within 60 KiB");
    check(f.read("localTexts[de-de:3].texts") == KILN_ERR_NOT_FOUND, "texts: a page past the last is not found");

    // an empty table: count 0, one empty page
    check(f.value("localTexts[en-us].count") == "0" && f.value("localTexts[en-us].pages") == "1" && f.value("localTexts[en-us].texts") == "[]",
          "an empty table: count 0, pages 1, texts []");
    // a language the game does not ship; a key that is no language
    check(f.read("localTexts[fr-fr].count") == KILN_ERR_NOT_FOUND && f.read("localTexts[fr-fr].pages") == KILN_ERR_NOT_FOUND &&
              f.read("localTexts[fr-fr].texts") == KILN_ERR_NOT_FOUND,
          "a language the game does not ship: count, pages and texts not found");
    check(f.read("localTexts[De-De].count") == KILN_ERR_NOT_FOUND && f.read("localTexts[de-de:x].texts") == KILN_ERR_NOT_FOUND &&
              f.read("localTexts[de-de:12345678].texts") == KILN_ERR_NOT_FOUND,
          "a key that is no language or page: not found");
    // the key's text as the Gate's reports name it
    char key_text[32] = {};
    size_t len = 0;
    KilnGateKey k{};
    check(lt::t_resolve_key(nullptr, ks("de-de:3"), &k) == KILN_OK && lt::t_format_key(nullptr, &k, key_text, sizeof key_text, &len) == KILN_OK &&
              std::string(key_text) == "de-de:3",
          "a key reads back as its text (de-de:3)");

    // the first read of a table reads its blob once; a later read of it reads none
    const int blobs = g_game.blob_reads;
    f.value("localTexts[de-de:2].texts");
    f.value("localTexts[de-de].count");
    check(g_game.blob_reads == blobs, "a parsed table is read again from memory (" + std::to_string(g_game.blob_reads) + " blob reads)");
    // two languages stay parsed: a third (pt-br) drops the one read longest ago (en-us), which is then read again
    g_game.langs[0].resident = true;
    check(f.value("localTexts[pt-br].count") == "1" && f.value("localTexts[de-de].count") == "6" && g_game.blob_reads == blobs + 1,
          "a third language: its blob alone is read, de-de is still parsed");
    check(f.value("localTexts[en-us].count") == "0" && g_game.blob_reads == blobs + 2, "... and en-us is read again");
}

void test_byte_limits() {
    reset_game();
    // Padding makes the raw byte limit observable independently of the much smaller escaped row.
    std::string padded = "ok";
    padded.resize(65536, '\0');
    const std::string small = R"({"tag":1,"text":"ok"})";
    const std::string fill = text_for_row(3, 60 * 1024 - small.size() - 3);  // two brackets and a comma
    g_game.langs[1].bytes = blob({{1, padded}, {2, padded + '\0'}, {3, fill}, {4, "next"}});
    Fixture f;
    const auto page = f.value("localTexts[de-de].texts");
    check(f.value("localTexts[de-de].count") == "3" && page.starts_with("[" + small + ","),
          "raw length before trimming: 65,536 bytes kept, 65,537 omitted");
    check(page.size() == 60 * 1024 && f.value("localTexts[de-de].pages") == "2" &&
              f.value("localTexts[de-de:1].texts") == R"([{"tag":4,"text":"next"}])",
          "a multi-row page fills exactly 60 KiB including brackets and comma, then splits");
}

void test_not_yet_and_no_table() {
    reset_game();
    g_game.langs[1].bytes = blob({{1, "a"}, {2, "bc"}});
    put32(g_game.langs[1].bytes, 8 + 24 + 8, 1000);  // de-de: a text past the blob: no table
    g_game.collection_listed = false;
    Fixture f;
    // the collection not readable yet (the game has not opened its content index): unavailable, read again after 5 s
    check(f.read("localTexts[en-us].languages") == KILN_ERR_UNAVAILABLE && f.read("localTexts[en-us].shipped") == KILN_ERR_UNAVAILABLE &&
              f.read("localTexts[en-us].count") == KILN_ERR_UNAVAILABLE,
          "no collection yet: languages, shipped and count unavailable");
    g_game.collection_listed = true;
    check(f.read("localTexts[en-us].languages") == KILN_ERR_UNAVAILABLE, "... and still unavailable within 5 s of the failed read");
    g_ticks += 5001;
    check(f.value("localTexts[en-us].languages") == R"(["pt-br","de-de","en-us"])", "... then read once 5 s have passed");
    // a blob not readable yet: unavailable, again within 5 s, then read
    check(f.read("localTexts[pt-br].count") == KILN_ERR_UNAVAILABLE, "pt-br's blob not readable yet: count unavailable");
    g_game.langs[0].resident = true;
    check(f.read("localTexts[pt-br].texts") == KILN_ERR_UNAVAILABLE, "... and still unavailable within 5 s");
    g_ticks += 5001;
    check(f.value("localTexts[pt-br].count") == "1" && f.value("localTexts[pt-br].texts") == R"([{"tag":9,"text":"Toras"}])",
          "... then read once 5 s have passed");
    // A malformed blob stays failed while its slot is cached, with only one warning.
    check(f.read("localTexts[de-de].count") == KILN_ERR_INTERNAL, "de-de's blob is no table: count internal");
    const int reads = g_game.blob_reads;
    g_ticks += 60000;
    check(f.read("localTexts[de-de:0].texts") == KILN_ERR_INTERNAL && f.read("localTexts[de-de].pages") == KILN_ERR_INTERNAL &&
              g_game.blob_reads == reads, "... texts and pages too, without retrying a cached malformed blob");
    size_t said = 0;
    for (const std::string& l : kc::g_log) said += l.find("does not read as a text table") != std::string::npos;
    check(said == 1, "kiln.log says so once (" + std::to_string(said) + ")");
    check(f.value("localTexts[en-us].shipped") == "true", "another language still reads");
}

// the fields' state is unproven (schema/registry/localTexts.json): what a mod sees when it reads, writes or holds one
void test_unproven_and_read_only() {
    reset_game();
    Fixture f;
    uint32_t mapping = 99;
    const std::string why = f.catalog_reason("localTexts[de-de].count", &mapping);
    check(mapping == KILN_REGISTRY_UNPROVEN && starts(why, "gate:unproven: no game client runs in a lab"),
          "the catalog: count unproven, with the schema's reason (" + why + ")");
    check(f.value("localTexts[de-de].count") == "6" && f.read("localTexts[de-de:1].texts") == KILN_OK,
          "the unproven state refuses no read");
    KilnGateResult w = f.write("localTexts[de-de:x].count", gt::vi(5));
    check(w.outcome == KILN_GATE_REFUSED && starts(w.reason, "gate:no_key: "), "a malformed text key fails before the mapping check");
    w = f.write("localTexts[de-de].count", gt::vi(5));
    check(w.outcome == KILN_GATE_REFUSED && starts(w.reason, "gate:unproven: "), std::string("a write: refused gate:unproven (") + w.reason + ")");
    w = f.write("localTexts[de-de].texts", KilnContentValue{}, R"({"add":[{"tag":1,"text":"x"}]})");
    check(w.outcome == KILN_GATE_REFUSED && starts(w.reason, "gate:unproven: "), std::string("a list write: refused gate:unproven (") + w.reason + ")");
    KilnResult rc = KILN_OK;
    KilnGateResult h = f.hold("localTexts[de-de].count", gt::vi(5), &rc);
    check(rc == KILN_ERR_UNAVAILABLE && h.outcome == KILN_GATE_REFUSED && starts(h.reason, "gate:unproven: "),
          std::string("a hold: refused gate:unproven (") + h.reason + ")");
    check(f.value("localTexts[de-de].count") == "6", "nothing changed");
    // a proof maps the field: the same write and hold are still refused, now gate:read_only (the state only named the refusal)
    const uint32_t count = g_first + lt::kCount;
    check(f.g->set_mapping(count, KILN_REGISTRY_MAPPED, ks("")) == KILN_OK, "set_mapping: count mapped");
    check(f.catalog_reason("localTexts[de-de].count", &mapping) == "gate:read_only: count cannot be written" && mapping == KILN_REGISTRY_MAPPED,
          "the catalog: count read-only once mapped");
    w = f.write("localTexts[de-de].count", gt::vi(5));
    check(w.outcome == KILN_GATE_REFUSED && std::string(w.reason) == "gate:read_only: count cannot be written",
          std::string("mapped, a write: refused gate:read_only (") + w.reason + ")");
    h = f.hold("localTexts[de-de].count", gt::vi(5), &rc);
    check(rc == KILN_ERR_UNAVAILABLE && h.outcome == KILN_GATE_REFUSED && std::string(h.reason) == "gate:read_only: count cannot be held",
          std::string("mapped, a hold: refused gate:read_only (") + h.reason + ")");
    check(f.value("localTexts[de-de].count") == "6", "the read the same");
}

// a dedicated server: the kind exists only to be refused
void test_dedicated_server() {
    reset_game();
    Fixture f(KILN_SIDE_SERVER);
    check(g_kind != 0, "the binder registers the kind on a server too");
    check(f.read("localTexts[en-us].languages") == KILN_ERR_UNAVAILABLE && f.read("localTexts[en-us].shipped") == KILN_ERR_UNAVAILABLE &&
              f.read("localTexts[de-de].count") == KILN_ERR_UNAVAILABLE && f.read("localTexts[de-de].pages") == KILN_ERR_UNAVAILABLE &&
              f.read("localTexts[de-de].texts") == KILN_ERR_UNAVAILABLE,
          "a server: every read unavailable");
    check(g_game.resource_reads == 0 && g_game.blob_reads == 0, "... and the game's data is never read");
    KilnGateResult w = f.write("localTexts[de-de].count", gt::vi(5));
    check(w.outcome == KILN_GATE_REFUSED && starts(w.reason, "gate:unproven: "),
          std::string("a server's write while unproven: refused gate:unproven (") + w.reason + ")");
    KilnResult rc = KILN_OK;
    auto h = f.hold("localTexts[de-de].count", gt::vi(5), &rc);
    check(rc == KILN_ERR_UNAVAILABLE && h.outcome == KILN_GATE_REFUSED && starts(h.reason, "gate:unproven: "),
          "a server's native hold while unproven: gate:unproven on the ticket");
    f.g->set_mapping(g_first + lt::kCount, KILN_REGISTRY_MAPPED, ks(""));
    w = f.write("localTexts[de-de].count", gt::vi(5));
    check(w.outcome == KILN_GATE_REFUSED && starts(w.reason, "gate:client_owned: "),
          std::string("mapped, a server's write: refused gate:client_owned (") + w.reason + ")");
    h = f.hold("localTexts[de-de].count", gt::vi(5), &rc);
    check(rc == KILN_ERR_UNAVAILABLE && h.outcome == KILN_GATE_REFUSED && starts(h.reason, "gate:read_only: "),
          "mapped, a server's native hold: gate:read_only before side");
}

// the binder names at most 256 languages in keys (its memory bound): a language named before still resolves
void test_key_bound() {
    reset_game();
    Fixture f;
    check(f.value("localTexts[de-de].count") == "6", "de-de read first");
    char name[16];
    for (int i = 0; i < 255; ++i) {
        std::snprintf(name, sizeof name, "zz-%03d", i);
        f.read(std::string("localTexts[") + name + "].shipped");
    }
    check(lt::g_keys.size() == 256, "256 languages named (" + std::to_string(lt::g_keys.size()) + ")");
    check(f.read("localTexts[en-us].shipped") == KILN_ERR_NOT_FOUND, "a 257th language is no key (gate:no_key)");
    check(f.value("localTexts[de-de:2].texts").find("danach") != std::string::npos, "a language named before still reads, any page");
}

}  // namespace

int main() {
    std::setvbuf(stdout, nullptr, _IONBF, 0);  // every line before a sanitizer stops the run
    test_reads();
    test_byte_limits();
    test_not_yet_and_no_table();
    test_unproven_and_read_only();
    test_dedicated_server();
    test_key_bound();
    return gt::finish("localtexts-gate-test");
}
