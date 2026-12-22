// SPDX-License-Identifier: MIT
// gate: binder assets (kiln.assets is the asset registry's binder: its Gate kind's reads, layer writes and loaded-scalar journal)
// kiln.assets as the Gate's asset registry binder (DESIGN 6.1, decision 14; schema/registry/assets.json): one LAYERED kind
// "assets" (KILN_GATE_SPACE_ASSET, key KILN_GATE_KEY_ASSET, NO_SAVE) over kiln.internal.gate. kiln.assets keeps each owner's
// layers (its store's registrations): a Gate write of override is that owner's layer (a resource put, a blob override, a
// retexture, from a file of the owner's own assets folder or from another asset of the same kind: what that asset serves at the
// write, with every list it refers to brought into the copy when kiln.content is here, kiln.internal.resource_rules); removing the owner takes it
// off as every registration (revert_owner, the core's revoke). Reads and the journal are the asset registry's entries
// (registry.h). The loaded field journals the run-time writers' loaded-resource scalar writes (loaded_prod.cpp) as their
// one-time writes, put back by a compare-exchange off the world thread when the writer is removed.
// Threads: resolve_key / format_key any thread (the key table's own lock, nothing else); read, write, journal any thread (the
// store's lock and the registry's build; no Gate lock is taken from here).
#include <algorithm>
#include <cstdio>
#include <map>
#include <mutex>
#include <optional>
#include <string>
#include <vector>

#include "../../core/src/gate_assets_schema.g.h"
#include "../content/include/kiln_resource_rules.h"
#include "assets.h"
#include "nlohmann/json.hpp"
#include "registry.h"

namespace ka {
namespace {

using nlohmann::json;

const KilnGateInternalApi* g_gate = nullptr;
uint32_t g_kind = 0, g_first = 0;
uint32_t f_kind = UINT32_MAX, f_source = UINT32_MAX, f_override = UINT32_MAX, f_layers = UINT32_MAX, f_used = UINT32_MAX,
         f_loaded = UINT32_MAX;
KilnGateKindDesc g_desc{};

// Keys: one number per asset (or loaded scalar) whatever namespace a ref names it by; its text as first named
std::mutex g_key_mu;
std::map<std::string, uint64_t> g_num;  // canonical -> number (1-based)
std::vector<std::pair<std::string, std::string>> g_keys;  // number - 1 -> (canonical, text)

std::string canonical_of(const reg::Id& id) {
    if (id.form == reg::Id::Place) {
        reg::Id base = id;
        base.form = reg::Id::Resource;
        return reg::canonical(base) + "@" + std::to_string(id.offset) + ":" + std::to_string(id.width);
    }
    return reg::canonical(id);
}
uint64_t intern(const std::string& canon, const std::string& text) {
    std::lock_guard lock(g_key_mu);
    auto [it, fresh] = g_num.try_emplace(canon, g_keys.size() + 1);
    if (fresh) g_keys.emplace_back(canon, text);
    return it->second;
}
bool key_text(uint64_t n, std::string* text) {
    std::lock_guard lock(g_key_mu);
    if (n < 1 || n > g_keys.size()) return false;
    *text = g_keys[n - 1].second;
    return true;
}
std::optional<reg::Id> key_id(const KilnGateKey* key) {
    std::string text, why;
    if (!key || key->kind != KILN_GATE_KEY_ASSET || !key_text(key->a, &text)) return std::nullopt;
    return reg::parse_id(text, &why);
}
KilnAssetKey asset_key(const reg::Id& id) {
    KilnAssetKey k{};
    std::memcpy(k.guid, id.guid, 16);
    k.type = id.type;
    k.part = id.part;
    return k;
}
void refuse(KilnGateResult* out, const std::string& why) {
    out->outcome = KILN_GATE_REFUSED;
    std::snprintf(out->reason, sizeof out->reason, "%s", why.c_str());
}
OwnerNameRec name_of(KilnOwner owner) {
    OwnerNameRec r;
    if (!g_gate || !g_gate->owner_info || !owner) return r;
    KilnGateOwnerInfo info{};
    info.size = sizeof info;
    const KilnResult rc = g_gate->owner_info(owner, &info);
    if (rc != KILN_OK && rc != KILN_ERR_REVOKED) return r;
    r.mod = info.mod, r.label = info.label, r.generation = info.generation;
    r.known = info.kind != KILN_GATE_OWNER_OTHER;
    r.service = info.kind == KILN_GATE_OWNER_SERVICE;  // Kiln's own: its layers take the mod they are for (layer_generation)
    if (!r.known) {  // an owner no rule names (a manifest's folder owner): the layer's own mod names it
        const bool id_like = !r.mod.empty() && std::all_of(r.mod.begin(), r.mod.end(), [](char c) {
            return (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
        });
        if (id_like && r.label.find(':') != std::string::npos) r.hint = r.mod;  // "skills:<mod>" (owner_mod, the I/O ring)
        r.label.clear(), r.mod.clear();
    }
    return r;
}

// ---- callbacks -------------------------------------------------------------------------------------------------------
KilnResult KILN_CALL resolve_key(void*, KilnStr text, KilnGateKey* out) {
    if (!out || (!text.ptr && text.len)) return KILN_ERR_INVALID_ARGUMENT;
    std::string why;
    const std::string t(text.ptr ? text.ptr : "", text.len);
    const auto id = reg::parse_id(t, &why);
    if (!id || id->form == reg::Id::File) return KILN_ERR_NOT_FOUND;  // a file is an override's value, never an entry
    *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ASSET, intern(canonical_of(*id), t), 0};
    return KILN_OK;
}
KilnResult KILN_CALL format_key(void*, const KilnGateKey* key, char* buf, size_t cap, size_t* len) {
    std::string text;
    if (!key || !key_text(key->a, &text)) return KILN_ERR_NOT_FOUND;
    if (len) *len = text.size();
    if (cap < text.size() + 1) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, text.data(), text.size());
    buf[text.size()] = 0;
    return KILN_OK;
}
int32_t KILN_CALL key_alive(void*, const KilnGateKey* key) { return key_id(key) ? 1 : 0; }

// The asset id of a key (a resource's, in the game's namespace: the canonical key is what matters; a reference's own id)
void key_text_of(const reg::Id& id, std::string* out) {
    *out = id.form == reg::Id::Ref    ? id.ns + ":" + id.kind + "/" + id.name
           : id.form == reg::Id::Blob ? reg::blob_id("game", id.size, id.h0, id.h1, id.h2)
                                      : reg::resource_id("game", id.type, id.guid, id.part, id.kind == "icon");
}

// The entry of a key (nullptr: no layer yet: a game asset nobody layers)
const reg::Entry* entry_of(const reg::Snapshot& s, const reg::Id& id) {
    const auto it = s.entries.find(reg::canonical(id));
    return it == s.entries.end() ? nullptr : &it->second;
}
std::string field_json(const reg::Id& id, uint32_t field) {
    if (field == f_loaded) {
        uint64_t bits = 0;
        return id.form == reg::Id::Place && loaded_scalar_now(asset_key(id), id.offset, id.width, &bits) ? std::to_string(bits) : "null";
    }
    std::string text;
    key_text_of(id, &text);
    // that entry's registrations alone when no build is kept (a reference's too): never every entry on a world's thread
    const auto snap = store_registry_snapshot_of(text);
    const reg::Entry* e = entry_of(*snap, id);
    if (field == f_kind) {
        const std::string kind = e ? e->kind : id.form == reg::Id::Blob ? "blob" : id.kind == "resource" ? reg::kind_of(id.type, false) : id.kind;
        return json(kind).dump();
    }
    if (field == f_source) return json(e ? e->source : "game").dump();
    if (field == f_layers) return std::to_string(e ? e->layers.size() : 0);
    if (field == f_used) return (e ? json(e->used_by) : json::array()).dump();
    if (field == f_override) {  // the served layer's: an asset or a file it serves instead
        if (e)
            for (const reg::Layer& l : e->layers)
                if (l.served && l.via == "gate") return json(l.source).dump();
        return "null";
    }
    return "null";
}
KilnResult KILN_CALL read(void*, const KilnGateKey* key, uint32_t field, KilnContentValue* out) {
    const auto id = key_id(key);
    if (!id || !out) return KILN_ERR_INVALID_ARGUMENT;
    if (field != f_layers && field != f_loaded) return KILN_ERR_INVALID_ARGUMENT;  // the others are text: read_json
    if (field == f_loaded && id->form != reg::Id::Place) return KILN_ERR_NOT_FOUND;
    try {
        const std::string j = field_json(*id, field);
        if (j == "null") return KILN_ERR_NOT_FOUND;
        *out = KilnContentValue{};
        out->type = KILN_CV_INT;
        out->i = static_cast<int64_t>(std::stoull(j));
        out->f = static_cast<double>(out->i);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}
KilnResult KILN_CALL read_json(void*, const KilnGateKey* key, uint32_t field, char* buf, size_t cap, size_t* len) {
    const auto id = key_id(key);
    if (!id) return KILN_ERR_INVALID_ARGUMENT;
    try {
        const std::string j = field_json(*id, field);
        if (len) *len = j.size();
        if (cap < j.size() + 1) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(buf, j.data(), j.size());
        buf[j.size()] = 0;
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}
KilnResult KILN_CALL journal_json(void*, const KilnGateKey* key, uint32_t, char* buf, size_t cap, size_t* len) {
    const auto id = key_id(key);
    std::string text;
    if (!id || !key_text(key->a, &text)) return KILN_ERR_INVALID_ARGUMENT;
    try {
        std::string j = store_registry_entry(text);
        if (j.empty()) j = json{{"id", text}, {"layers", json::array()}}.dump();
        if (len) *len = j.size();
        if (cap < j.size() + 1) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(buf, j.data(), j.size());
        buf[j.size()] = 0;
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

// kiln.content's data rules (kiln.internal.resource_rules): what they change in a resource they change where it is served, and
// a list they make longer lies beside it, so its bytes copied as they are served are right only at that address. Looked up per
// write (kiln.content may come after kiln.assets; Gate writes are few). nullptr: no kiln.content here, so no data rules either.
const KilnResourceRulesApi* resource_rules() {
    if (!g_api || !g_api->service) return nullptr;
    const auto* t = static_cast<const KilnResourceRulesApi*>(
        g_api->service(KilnStr{KILN_RESOURCE_RULES_SERVICE, sizeof(KILN_RESOURCE_RULES_SERVICE) - 1}, KILN_RESOURCE_RULES_VERSION));
    return t && t->header.version == KILN_RESOURCE_RULES_VERSION && t->header.size >= sizeof(KilnResourceRulesApi) && t->copy ? t : nullptr;
}

// Another asset's bytes for a copy: what it serves at this write, the data rules' values in (a clone's own fields, a pack's
// change), as 33.22 copied them, made whole by kiln.content: every list they refer to outside them is brought into the copy.
// false: refused (*out says why). *done false: kiln.content can't say (no table, no reflection of the type), so the bytes are
// read as served, as without kiln.content.
bool source_as_served(const KilnAssetKey& src, const std::string& text, std::vector<uint8_t>* bytes, bool* done, KilnGateResult* out) {
    *done = false;
    const KilnResourceRulesApi* rules = resource_rules();
    if (!rules) return true;
    char why[256] = {};
    size_t n = 0;
    KilnResult rc = rules->copy(&src, nullptr, 0, &n, why, sizeof why);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
        bytes->resize(n);
        rc = rules->copy(&src, bytes->data(), bytes->size(), &n, why, sizeof why);
    }
    if (rc == KILN_ERR_UNAVAILABLE) return true;
    if (rc == KILN_ERR_NOT_FOUND || (rc == KILN_OK && !n)) return refuse(out, "gate:no_key: no asset " + text), false;
    if (rc == KILN_ERR_INVALID_ARGUMENT)
        return refuse(out, "gate:refused: " + text + " cannot be copied: " + why + " (the copy would read memory beside it)"), false;
    if (rc != KILN_OK) return refuse(out, "gate:no_key: " + text + " cannot be read"), false;
    bytes->resize(n);
    *done = true;
    return true;
}

// One owner's override layer of an asset: the bytes of a file of its own mod's assets folder, or of another asset of the same
// kind. "" or null takes the owner's layer off.
void write_override(const reg::Id& id, const std::string& text, const KilnGateBindWrite* w, KilnGateResult* out) {
    const OwnerNameRec owner = name_of(w->owner);
    const KilnAssetKey k = asset_key(id);
    std::string why;
    if (text.empty()) {  // the owner's layer off: its resource and what it registered for it (a retexture's pixels), or its blob
        if (id.form == reg::Id::Blob) {
            const KilnContentHash h{id.size, id.h0, id.h1, id.h2};
            op_blob_remove(w->owner, &h);
        } else {
            std::string text_id;
            key_text_of(id, &text_id);
            store_remove_layer(w->owner, k, text_id);
        }
        return;
    }
    const auto value = reg::parse_id(text, &why);
    if (!value) return refuse(out, "gate:range: " + why);
    std::vector<uint8_t> bytes;
    if (value->form == reg::Id::File) {
        if (owner.mod.empty() || value->ns != owner.mod)
            return refuse(out, "gate:refused: a file override names a file of the writing mod's own assets folder (" +
                                   (owner.mod.empty() ? std::string("this owner is bound to no mod") : owner.mod + ":file/<path>") + ")");
        if (const KilnResult rc = gate_read_mod_file(owner.mod, value->name, &bytes, &why); rc != KILN_OK)
            return refuse(out, "gate:refused: " + value->name + ": " + why);
    } else if (value->form == reg::Id::Resource && id.form == reg::Id::Resource) {
        if (value->type != id.type) return refuse(out, "gate:range: an override names an asset of the same kind (" + text + " is another)");
        const KilnAssetKey src = asset_key(*value);
        bool done = false;
        if (!source_as_served(src, text, &bytes, &done, out)) return;
        if (!done) {
            size_t n = 0;
            if (op_resource_read(&src, nullptr, 0, &n) != KILN_ERR_BUFFER_TOO_SMALL || !n) return refuse(out, "gate:no_key: no asset " + text);
            bytes.resize(n);
            if (op_resource_read(&src, bytes.data(), bytes.size(), &n) != KILN_OK) return refuse(out, "gate:no_key: " + text + " cannot be read");
        }
    } else if (value->form == reg::Id::Blob && id.form == reg::Id::Blob) {
        if (value->size != id.size) return refuse(out, "gate:range: a blob is replaced by bytes of its size (" + text + " is another size)");
        const KilnContentHash src{value->size, value->h0, value->h1, value->h2};
        bytes.resize(value->size);
        size_t n = 0;
        if (op_blob_read(&src, bytes.data(), bytes.size(), &n) != KILN_OK || n != value->size) return refuse(out, "gate:no_key: no blob " + text);
    } else {
        return refuse(out, "gate:range: an override names a file of the mod (<mod>:file/<path>) or an asset of the same kind");
    }
    RegScope scope({"gate", "gate", text, owner.mod, "", ""});
    KilnResult rc = KILN_OK;
    if (id.form == reg::Id::Blob) {
        const KilnContentHash h{id.size, id.h0, id.h1, id.h2};
        if (bytes.size() != id.size) return refuse(out, "gate:range: a blob is replaced by bytes of its size (" + std::to_string(id.size) + ")");
        rc = op_blob_override(w->owner, &h, bytes.data(), bytes.size());
    } else if (value->form == reg::Id::File && (id.kind == "texture" || id.kind == "uiImage" || id.kind == "icon")) {
        rc = gate_texture_png(w->owner, &k, bytes.data(), bytes.size(), &why);  // a picture, re-encoded to the texture's format
    } else {
        size_t n = 0;
        const bool game = op_resource_read(&k, nullptr, 0, &n) == KILN_ERR_BUFFER_TOO_SMALL;
        rc = op_resource_put(w->owner, &k, bytes.data(), bytes.size(), game ? KILN_ASSET_PUT_OVERRIDE : 0);
    }
    if (rc != KILN_OK)
        return refuse(out, std::string(rc == KILN_ERR_UNAVAILABLE ? "gate:refused: " : "gate:range: ") +
                               (why.empty() ? "kiln.assets did not take the layer (" + std::to_string(rc) + ")" : why));
}

KilnResult KILN_CALL write(void*, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
    if (!key || !w || !out) return KILN_ERR_INVALID_ARGUMENT;
    out->outcome = KILN_GATE_APPLIED, out->reason[0] = 0;
    const auto id = key_id(key);
    if (!id) return refuse(out, "gate:no_key: no such asset"), KILN_OK;
    try {
        if (w->field == f_loaded && w->bind == KILN_GATE_BIND_REVERT && id->form == reg::Id::Place) {
            // a removed writer's scalar back: off the world thread (the engine's write gate refuses its own thread)
            uint64_t now = 0;
            if (!loaded_scalar_now(asset_key(*id), id->offset, id->width, &now)) return refuse(out, "gate:stale_key: the resource is not loaded"), KILN_OK;
            std::string text;
            key_text(key->a, &text);
            // PENDING with the revert's ticket: the Gate's removal row says "pending" until the thread's answer (gate_revert_done)
            loaded_revert_async(asset_key(*id), id->offset, id->width, now, static_cast<uint64_t>(w->value.i), text, w->ticket);
            out->outcome = KILN_GATE_PENDING;
            std::snprintf(out->reason, sizeof out->reason, "put back by a compare-exchange off the world thread (kiln.log says when)");
            return KILN_OK;
        }
        if (w->field != f_override) return refuse(out, "gate:read_only: the asset registry's only layer field is override"), KILN_OK;
        if (w->bind != KILN_GATE_BIND_LAYER) return refuse(out, "gate:use_a_layer: an asset's override is a layer"), KILN_OK;
        if (w->op != KILN_GATE_OP_SET) return refuse(out, "gate:range: an override is set, never added to"), KILN_OK;
        if (id->form == reg::Id::Place || id->form == reg::Id::Ref)
            return refuse(out, "gate:read_only: a reference or a loaded scalar takes no override (its service serves it)"), KILN_OK;
        std::string text;
        if (w->json.len) {
            const json v = json::parse(std::string(w->json.ptr, w->json.len), nullptr, false);
            if (v.is_string()) text = v.get<std::string>();
            else if (!v.is_null()) return refuse(out, "gate:range: an override is an asset id or a file of the mod, as text"), KILN_OK;
        }
        write_override(*id, text, w, out);
    } catch (...) {
        refuse(out, "gate:refused: kiln.assets failed to take the layer");
    }
    return KILN_OK;
}

}  // namespace

void gate_register_assets_kind() {
    using namespace kiln::gate::schema;
    if (!g_api || !g_api->service || g_gate) return;
    const auto* t = static_cast<const KilnGateInternalApi*>(
        g_api->service(KilnStr{KILN_GATE_INTERNAL_SERVICE, sizeof(KILN_GATE_INTERNAL_SERVICE) - 1}, KILN_GATE_INTERNAL_VERSION));
    if (!t || t->header.version != KILN_GATE_INTERNAL_VERSION || t->kind_desc_size != sizeof(KilnGateKindDesc) ||
        t->bind_write_size != sizeof(KilnGateBindWrite) || t->header.size < offsetof(KilnGateInternalApi, owner_info) + sizeof(void*) ||
        !t->register_kind) {
        LOGI("assets: no Gate on this build (kiln.internal.gate): the asset registry is reported without its Gate kind");
        return;
    }
    for (uint32_t i = 0; i < kAssetRegistryFieldCount; ++i) {
        const std::string n(kAssetRegistryFields[i].name.ptr, kAssetRegistryFields[i].name.len);
        uint32_t* at = n == "kind" ? &f_kind : n == "source" ? &f_source : n == "override" ? &f_override : n == "layers" ? &f_layers
                     : n == "usedBy" ? &f_used : n == "loaded" ? &f_loaded : nullptr;
        if (at) *at = i;
    }
    KilnGateKindDesc& d = g_desc;
    d.size = sizeof d, d.space = kAssetRegistrySpace;
    d.registry = KilnStr{kAssetRegistryRegistry, sizeof(kAssetRegistryRegistry) - 1};
    d.fields = kAssetRegistryFields, d.field_count = kAssetRegistryFieldCount;
    d.key_kind = kAssetRegistryKey;
    // assets are the process's (a game client's icons and textures, a server's resources): the world that runs here owns them
    d.world_kind = g_client ? KILN_WORLD_CLIENT : KILN_WORLD_SERVER;
    d.side = g_client ? KILN_SIDE_CLIENT : KILN_SIDE_SERVER;
    d.hold_point = KILN_GATE_POINT_PRE;
    d.flags = KILN_GATE_KIND_LAYERED | KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD;
    d.resolve_key = &resolve_key, d.format_key = &format_key, d.key_alive = &key_alive;
    d.read = &read, d.read_json = &read_json, d.write = &write, d.journal_json = &journal_json;
    g_gate = t;
    set_owner_names(&name_of);
    const KilnResult rc = t->register_kind(g_self, &d, &g_kind, &g_first);
    if (rc != KILN_OK) {
        LOGW("assets: the Gate did not take the assets kind (%d): asset layers are reported, not writable through the Gate", static_cast<int>(rc));
        return;
    }
    LOGI("assets: the asset registry is a kind of the Gate (%u fields; layers of %s)", kAssetRegistryFieldCount,
         g_client ? "this game" : "this server");
}

void gate_revert_done(uint64_t ticket, uint32_t outcome, const std::string& reason) {
    if (!ticket || !g_gate || !g_gate->complete) return;
    KilnGateResult r{};
    r.size = sizeof r;
    r.ticket = ticket;
    r.outcome = outcome;
    std::snprintf(r.reason, sizeof r.reason, "%s", reason.c_str());
    g_gate->complete(ticket, &r);
}

void gate_note_loaded(KilnOwner owner, const KilnAssetKey& key, size_t offset, uint32_t width, uint64_t before, uint64_t after,
                      const std::string& writer) {
    if (!g_gate || !g_kind || !g_gate->note || f_loaded == UINT32_MAX || !owner) return;
    try {
        const std::string asset = reg::resource_id("game", key.type, key.guid, key.part, false);
        const std::string text = reg::place_id(asset, offset, width);
        std::string why;
        const auto id = reg::parse_id(text, &why);
        if (!id) return;
        const KilnGateKey k{sizeof(KilnGateKey), KILN_GATE_KEY_ASSET, intern(canonical_of(*id), text), 0};
        KilnContentValue b{}, a{};
        b.type = a.type = KILN_CV_INT;
        b.i = static_cast<int64_t>(before), a.i = static_cast<int64_t>(after);
        b.f = static_cast<double>(b.i), a.f = static_cast<double>(a.i);
        g_gate->note(owner, g_first + f_loaded, &k, &b, &a, KILN_GATE_ONCE, KilnStr{writer.data(), writer.size()});
    } catch (...) {
    }
}

}  // namespace ka
