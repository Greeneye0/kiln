// SPDX-License-Identifier: MIT
// gate: binder localTexts (the game client's text tables, read-only pages of a client-owned kind; DESIGN 2.6, D12; lane G3b)
//
// kiln.content's binder of the Gate's instance registry localTexts (schema/registry/localTexts.json): on a game client the
// game's own texts per language, read from its loca tables (localtexts.h has the format and the pages), so that Kiln's readers
// of them (Kiln.Api's GameTextStore: Content.TextIn / TryGetTexts / LoadTextsAsync, Items.Description, the game's names in
// GameNames) take them from the Gate, not from bytes of their own. Why the client's Gate and not a raw view of the Native tier:
// the tables are content blobs kiln.assets streams from the game's container files, with no address the raw tier could
// classify or guard; they exist only on a game client (a dedicated server's data has none), which is a client-owned kind
// (owner decision 12); and the client's Gate is there from the core's start, so the kind answers in the main menu and on a
// joined client, where the registry views (open after the registry stage) do not.
//
// Key: a language and a page, "de-de" (page 0) or "de-de:3" (KILN_GATE_KEY_ID; a: the binder's number of the language with
// the top bit set, so it never reads as a Gate-interned id; b: the page). Fields: languages (the shipped ones, any key),
// shipped, count, pages, texts (the page's rows). Every read runs on the caller's thread (KILN_GATE_KIND_READ_ANY_THREAD): the
// first read of a language reads and parses its blob (tens of milliseconds, a few MB) there, which GameTextStore does on a
// worker; a reader of another language or of the languages list never waits for it. Two languages are kept parsed.
// Refusals: the core refuses every write and hold before this binder (gate:unproven while the fields are unproven; then
// gate:read_only, or gate:client_owned for a server's write). On a dedicated server every read is KILN_ERR_UNAVAILABLE; a
// language the game does not ship: shipped false, count/pages/texts KILN_ERR_NOT_FOUND; the collection or the blob not
// readable yet (the game has not opened its content index): KILN_ERR_UNAVAILABLE; a blob that does not read as a text table on
// this build: KILN_ERR_INTERNAL, and kiln.log says so once.
#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <list>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "../../core/src/gate_schema.g.h"
#include "content.h"
#include "localtexts.h"
#include "services/kiln_types.h"

namespace kc::localtexts {

namespace {

namespace gs = kiln::gate::schema;

const KilnTypesApi* types() {
    const auto* t = g_api ? static_cast<const KilnTypesApi*>(g_api->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, 1)) : nullptr;
    return t && t->type_by_name && t->type_info && t->type_field && t->type_enum ? t : nullptr;
}
const KilnAssetsApi* assets() {
    const auto* a = g_api ? static_cast<const KilnAssetsApi*>(g_api->service(KilnStr{KILN_ASSETS_SERVICE, sizeof(KILN_ASSETS_SERVICE) - 1}, 1)) : nullptr;
    return a && a->header.size >= offsetof(KilnAssetsApi, blob_read_resident) + sizeof(void*) && a->resource_list && a->resource_read &&
                   a->blob_read_resident
               ? a
               : nullptr;
}
KilnStr kstr(const char* s) { return KilnStr{s, std::strlen(s)}; }

// ---- the layout from the game's reflection

const KilnType* type_named(const KilnTypesApi* t, const char* name) { return t->type_by_name(kstr(name)); }
int64_t size_of(const KilnTypesApi* t, const char* type) {
    const KilnType* ty = type_named(t, type);
    KilnTypeInfo info{};
    info.size = sizeof info;
    return ty && t->type_info(ty, &info) == KILN_OK ? static_cast<int64_t>(info.type_size) : -1;
}
// a member's offset, its own or a base class's (the base sits at offset 0)
int64_t offset_of(const KilnTypesApi* t, const char* type, const char* field) {
    const KilnType* ty = type_named(t, type);
    for (int depth = 0; ty && depth < 8; ++depth) {
        KilnTypeInfo info{};
        info.size = sizeof info;
        if (t->type_info(ty, &info) != KILN_OK) return -1;
        for (uint32_t i = 0; i < info.field_count; ++i) {
            KilnTypeField f{};
            if (t->type_field(ty, i, &f) == KILN_OK && f.name.ptr && f.name.len == std::strlen(field) && std::memcmp(f.name.ptr, field, f.name.len) == 0)
                return static_cast<int64_t>(f.offset);
        }
        ty = info.inner;  // the base class
    }
    return -1;
}
Layout reflected(const KilnTypesApi* t) {
    Layout l;
    l.languages = offset_of(t, "keen::LocaTagCollectionResource", "languages");
    l.language_stride = size_of(t, "keen::LocaTagCollectionResourceLanguage");
    l.language_value = offset_of(t, "keen::LocaTagCollectionResourceLanguage", "language");
    l.language_data = offset_of(t, "keen::LocaTagCollectionResourceLanguage", "data");
    l.tag_stride = size_of(t, "keen::LocaTagResource");
    l.tag_id = offset_of(t, "keen::LocaTagResource", "id");
    l.tag_text = offset_of(t, "keen::LocaTagResource", "text");
    return l;
}

// ---- the collection: the shipped languages, read once (again 5 s after a failed read)

struct Shipped {
    std::string key;  // "de-de"
    uint8_t hash[16];
};
struct Collection {
    Layout layout;
    std::vector<Shipped> languages;  // the game's order; a value without a LanguageId name is left out
};

std::mutex g_cmu;  // the collection (short: one 640-byte resource); never held while a table is parsed
std::shared_ptr<const Collection> g_collection;
uint64_t g_collection_failed_at = 0;

std::shared_ptr<const Collection> collection() {
    std::lock_guard l(g_cmu);
    if (g_collection) return g_collection;
    const uint64_t now = GetTickCount64();
    if (g_collection_failed_at && now - g_collection_failed_at < 5000) return nullptr;
    g_collection_failed_at = now;
    const KilnTypesApi* t = types();
    const KilnAssetsApi* a = assets();
    if (!t || !a) return nullptr;
    auto c = std::make_shared<Collection>();
    c->layout = reflected(t);
    const KilnType* coll = type_named(t, "keen::LocaTagCollectionResource");
    KilnTypeInfo info{};
    info.size = sizeof info;
    if (!c->layout.valid() || !coll || t->type_info(coll, &info) != KILN_OK) return nullptr;
    size_t n = 0;
    a->resource_list(info.hash, nullptr, 0, &n);
    std::vector<KilnAssetKey> keys(n);
    size_t got = 0;
    if (!n || a->resource_list(info.hash, keys.data(), keys.size(), &got) != KILN_OK) return nullptr;
    std::vector<uint8_t> bytes;
    for (size_t i = 0; i < std::min(got, keys.size()) && bytes.empty(); ++i) {
        if (keys[i].part != 0) continue;
        size_t len = 0;
        if (a->resource_read(&keys[i], nullptr, 0, &len) != KILN_ERR_BUFFER_TOO_SMALL || !len) continue;
        bytes.resize(len);
        if (a->resource_read(&keys[i], bytes.data(), bytes.size(), &len) != KILN_OK) bytes.clear();
    }
    const auto langs = bytes.empty() ? std::nullopt : languages(bytes.data(), bytes.size(), c->layout);
    if (!langs) return nullptr;
    // keen::LanguageId's names: value -> "de-de" (the first name of a value wins)
    const KilnType* lid = type_named(t, "keen::LanguageId");
    KilnTypeInfo li{};
    li.size = sizeof li;
    std::vector<std::pair<int64_t, std::string>> names;
    if (lid && t->type_info(lid, &li) == KILN_OK)
        for (uint32_t i = 0; i < li.field_count; ++i) {
            KilnStr name{};
            int64_t value = 0;
            if (t->type_enum(lid, i, &name, &value) == KILN_OK && name.ptr) names.emplace_back(value, language_key(std::string_view(name.ptr, name.len)));
        }
    for (const Language& g : *langs)
        for (const auto& [value, key] : names)
            if (value == g.value) {
                Shipped s{key, {}};
                std::memcpy(s.hash, g.hash, 16);
                c->languages.push_back(std::move(s));
                break;
            }
    g_collection = c;
    g_collection_failed_at = 0;
    return g_collection;
}

// ---- tables: the two most recently read languages, parsed

struct Parsed {
    std::string key;
    std::mutex once;                     // one parse of a language at a time; other languages do not wait for it
    std::shared_ptr<const Table> table;  // set when parsed
    KilnResult failed = KILN_OK;         // the last parse's refusal (UNAVAILABLE: not readable yet, retried; INTERNAL: no table)
    uint64_t failed_at = 0;
};
std::mutex g_tmu;  // the list below only (a leaf)
std::list<std::shared_ptr<Parsed>> g_tables;
std::atomic<bool> g_warned{false};

std::shared_ptr<Parsed> slot(const std::string& key) {
    std::lock_guard l(g_tmu);
    for (auto it = g_tables.begin(); it != g_tables.end(); ++it)
        if ((*it)->key == key) {
            g_tables.splice(g_tables.begin(), g_tables, it);  // most recently used first
            return g_tables.front();
        }
    auto p = std::make_shared<Parsed>();
    p->key = key;
    g_tables.push_front(p);
    while (g_tables.size() > 2) g_tables.pop_back();  // a reader holding a dropped one keeps it alive until it is done
    return p;
}

KilnResult table_of(const std::string& key, std::shared_ptr<const Table>* out) {
    const auto c = collection();
    if (!c) return KILN_ERR_UNAVAILABLE;
    const Shipped* s = nullptr;
    for (const Shipped& x : c->languages)
        if (x.key == key) s = &x;
    if (!s) return KILN_ERR_NOT_FOUND;
    const auto p = slot(key);
    std::lock_guard once(p->once);
    if (p->table) return *out = p->table, KILN_OK;
    if (p->failed == KILN_ERR_INTERNAL) return KILN_ERR_INTERNAL;
    if (p->failed && GetTickCount64() - p->failed_at < 5000) return p->failed;
    const KilnAssetsApi* a = assets();
    if (!a) return KILN_ERR_UNAVAILABLE;
    KilnContentHash h{};
    std::memcpy(&h, s->hash, sizeof h);
    std::vector<uint8_t> blob(h.size);
    size_t got = 0;
    if (h.size == 0 || h.size > (64u << 20) || a->blob_read_resident(&h, blob.data(), blob.size(), &got) != KILN_OK || got != h.size) {
        p->failed = KILN_ERR_UNAVAILABLE, p->failed_at = GetTickCount64();
        return KILN_ERR_UNAVAILABLE;
    }
    auto t = table(blob.data(), blob.size(), c->layout);
    if (!t) {
        p->failed = KILN_ERR_INTERNAL;
        if (!g_warned.exchange(true))
            LOGW("localTexts: the game's %s text blob does not read as a text table on this build (Kiln's text readers show none)", key.c_str());
        return KILN_ERR_INTERNAL;
    }
    p->table = std::make_shared<const Table>(std::move(*t));
    p->failed = KILN_OK;
    return *out = p->table, KILN_OK;
}

// ---- keys: the binder's numbers of languages (a's low bits), the page in b

constexpr uint64_t kTag = 1ull << 63;
std::mutex g_kmu;
std::vector<std::string> g_keys;  // at most 256 languages named in keys

KilnResult KILN_CALL t_resolve_key(void*, KilnStr text, KilnGateKey* out) {
    std::string lang;
    uint32_t page = 0;
    if (!parse_key(std::string_view(text.ptr ? text.ptr : "", text.len), &lang, &page)) return KILN_ERR_NOT_FOUND;
    std::lock_guard l(g_kmu);
    size_t i = 0;
    while (i < g_keys.size() && g_keys[i] != lang) ++i;
    if (i == g_keys.size()) {
        if (g_keys.size() >= 256) return KILN_ERR_NOT_FOUND;
        g_keys.push_back(lang);
    }
    *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ID, kTag | i, page};
    return KILN_OK;
}
bool key_language(const KilnGateKey& key, std::string* lang) {
    if (!(key.a & kTag)) return false;
    std::lock_guard l(g_kmu);
    const uint64_t i = key.a & ~kTag;
    if (i >= g_keys.size()) return false;
    *lang = g_keys[i];
    return true;
}
KilnResult KILN_CALL t_format_key(void*, const KilnGateKey* key, char* buf, size_t cap, size_t* len) {
    std::string lang;
    if (!key || !key_language(*key, &lang)) lang = "?";
    if (key && key->b) lang += ":" + std::to_string(key->b);
    if (len) *len = lang.size();
    if (!buf || cap <= lang.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, lang.c_str(), lang.size() + 1);
    return KILN_OK;
}

bool on_client() { return g_api && g_api->side() == KILN_SIDE_CLIENT; }

// fields in schema order: languages, shipped, count, pages, texts (gs::kLocalTextsFields)
enum : uint32_t { kLanguages = 0, kShipped = 1, kCount = 2, kPages = 3, kTexts = 4 };
static_assert(gs::kLocalTextsFieldCount == 5, "localTexts' fields are languages, shipped, count, pages, texts");

KilnResult KILN_CALL t_read(void*, const KilnGateKey* key, uint32_t field, KilnContentValue* out) {
    if (!key || !out) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_client()) return KILN_ERR_UNAVAILABLE;
    std::string lang;
    if (!key_language(*key, &lang)) return KILN_ERR_NOT_FOUND;
    *out = KilnContentValue{};
    if (field == kShipped) {
        const auto c = collection();
        if (!c) return KILN_ERR_UNAVAILABLE;
        bool shipped = false;
        for (const Shipped& s : c->languages) shipped = shipped || s.key == lang;
        out->type = KILN_CV_BOOL, out->i = shipped ? 1 : 0, out->f = out->i;
        return KILN_OK;
    }
    if (field != kCount && field != kPages) return KILN_ERR_INVALID_ARGUMENT;  // the lists read with read_json
    std::shared_ptr<const Table> t;
    if (const KilnResult rc = table_of(lang, &t)) return rc;
    out->type = KILN_CV_INT, out->i = static_cast<int64_t>(field == kCount ? t->count : t->pages()), out->f = static_cast<double>(out->i);
    return KILN_OK;
}

KilnResult copy(const std::string& s, char* buf, size_t cap, size_t* len) {
    if (len) *len = s.size();
    if (!buf || cap <= s.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, s.c_str(), s.size() + 1);
    return KILN_OK;
}

KilnResult KILN_CALL t_read_json(void*, const KilnGateKey* key, uint32_t field, char* buf, size_t cap, size_t* len) {
    if (!key) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_client()) return KILN_ERR_UNAVAILABLE;
    std::string lang;
    if (!key_language(*key, &lang)) return KILN_ERR_NOT_FOUND;
    if (field == kLanguages) {
        const auto c = collection();
        if (!c) return KILN_ERR_UNAVAILABLE;
        nlohmann::json a = nlohmann::json::array();
        for (const Shipped& s : c->languages) a.push_back(s.key);
        return copy(a.dump(), buf, cap, len);
    }
    if (field != kTexts) return KILN_ERR_INVALID_ARGUMENT;
    std::shared_ptr<const Table> t;
    if (const KilnResult rc = table_of(lang, &t)) return rc;
    if (key->b >= t->pages()) return KILN_ERR_NOT_FOUND;
    return copy(page_json(*t, static_cast<size_t>(key->b)), buf, cap, len);
}

// every value of the kind is a view: the core refuses a write before it gets here (the file's header says how)
KilnResult KILN_CALL t_write(void*, const KilnGateKey*, const KilnGateBindWrite*, KilnGateResult* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    out->outcome = KILN_GATE_REFUSED;
    std::snprintf(out->reason, sizeof out->reason, "gate:read_only: localTexts' values are the game's texts (a view)");
    return KILN_OK;
}

}  // namespace

void attach() {
    const auto* t = g_api ? static_cast<const KilnGateInternalApi*>(g_api->service(
                                KilnStr{KILN_GATE_INTERNAL_SERVICE, sizeof(KILN_GATE_INTERNAL_SERVICE) - 1}, KILN_GATE_INTERNAL_VERSION))
                          : nullptr;
    if (!t || t->header.version != KILN_GATE_INTERNAL_VERSION || t->kind_desc_size != sizeof(KilnGateKindDesc) ||
        t->header.size < offsetof(KilnGateInternalApi, register_kind) + sizeof(t->register_kind) || !t->register_kind) {
        LOGW("localTexts: no kiln.internal.gate of this build: the game's texts are not on the Gate (Kiln's text readers show none)");
        return;
    }
    static KilnGateKindDesc d{};
    d.size = sizeof d;
    d.space = KILN_GATE_SPACE_INST;
    d.registry = KilnStr{gs::kLocalTextsRegistry, std::strlen(gs::kLocalTextsRegistry)};
    d.fields = gs::kLocalTextsFields;
    d.field_count = gs::kLocalTextsFieldCount;
    d.key_kind = gs::kLocalTextsKey;
    d.world_kind = KILN_WORLD_CLIENT;
    d.side = gs::kLocalTextsSide;
    d.hold_point = KILN_GATE_POINT_PRE;
    d.flags = KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD;
    d.resolve_key = &t_resolve_key;
    d.format_key = &t_format_key;
    d.read = &t_read;
    d.read_json = &t_read_json;
    d.write = &t_write;
    uint32_t kind = 0, first = 0;
    const KilnResult rc = t->register_kind(g_owner, &d, &kind, &first);
    if (rc != KILN_OK) LOGW("localTexts: the Gate refused the kind (rc %d): Kiln's text readers show none", static_cast<int>(rc));
}

}  // namespace kc::localtexts
