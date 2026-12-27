// SPDX-License-Identifier: MIT
// kiln.content registry stage: the model (model.h).
#include "model.h"
#include "base_progress.h"
#include "sha1.h"
#include "declared.h"

#include <algorithm>
#include <cctype>
#include <charconv>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <unordered_map>

#include "formulas.h"
#include "live_conv.h"
#include "model_bytes.h"
#include "knowledge_rewards.h"

namespace kc {  // content.h's, declared here: content.h cannot share a unit with the registry's headers
std::string guid_text(const uint8_t g[16]);
bool guid_parse(const std::string& s, uint8_t out[16]);
uint32_t fnv1a(const void* data, size_t n);
}  // namespace kc

namespace kc::registry::model {

namespace {

constexpr size_t kMaxResource = 64u << 20;  // bytes of one resource the model reads
constexpr size_t kMaxWalk = 4096;           // a drop table's stacks

std::string lc(std::string s) {
    for (char& c : s)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}

struct AssetKey {
    uint8_t guid[16];
    uint32_t type;
    uint32_t part;
    bool operator==(const AssetKey& o) const {
        return type == o.type && part == o.part && std::memcmp(guid, o.guid, 16) == 0;
    }
};
AssetKey asset_key(const KilnAssetKey& k) {
    AssetKey a;
    std::memcpy(a.guid, k.guid, 16);
    a.type = k.type;
    a.part = k.part;
    return a;
}
struct AssetKeyHash {
    size_t operator()(const AssetKey& a) const noexcept {
        uint64_t h0 = 0, h1 = 0;
        std::memcpy(&h0, a.guid, 8);
        std::memcpy(&h1, a.guid + 8, 8);
        uint64_t h = h0 ^ (h1 * 0x9e3779b97f4a7c15ull) ^ (static_cast<uint64_t>(a.type) << 32) ^ a.part;
        h ^= h >> 30;
        h *= 0xbf58476d1ce4e5b9ull;
        h ^= h >> 27;
        h *= 0x94d049bb133111ebull;
        return static_cast<size_t>(h ^ (h >> 31));
    }
};
struct ArrayKey {
    AssetKey key;
    std::string array;
    bool operator==(const ArrayKey& o) const { return key == o.key && array == o.array; }
};
struct ArrayKeyHash {
    size_t operator()(const ArrayKey& a) const noexcept {
        return AssetKeyHash{}(a.key) ^ (std::hash<std::string>{}(a.array) * 0x9e3779b97f4a7c15ull);
    }
};

const json* member_ci(const json& o, const std::string& name) {
    if (!o.is_object()) return nullptr;
    if (const auto it = o.find(name); it != o.end()) return &*it;
    const std::string f = lc(name);
    for (auto it = o.begin(); it != o.end(); ++it)
        if (lc(it.key()) == f) return &it.value();
    return nullptr;
}

// A path ("a.b[3].c") over a decoded value. tmpl: the first segment may name a template's component by its type ("Gravity",
// "Gravity#1"), as gd::resolve's Root::Template does.
bool jwalk(const json& root, const std::string& path, bool tmpl, json* out, std::string* why) {
    const json* cur = &root;
    size_t i = 0;
    bool first = true;
    while (i < path.size()) {
        if (path[i] == '.') {
            ++i;
            continue;
        }
        if (path[i] == '[') {
            const size_t e = path.find(']', i);
            if (e == std::string::npos) return *why = "\"[\" without \"]\" in " + path, false;
            const std::string in = path.substr(i + 1, e - i - 1);
            if (!cur->is_array()) return *why = path.substr(0, i) + " is not a list", false;
            if (!in.empty() && !std::isdigit(static_cast<unsigned char>(in[0])) && in.size() > 2 && in.compare(in.size() - 2, 2, "#*") == 0) {
                // dev.32.2 (abilities' event lists): [<Type>#*] is every element of that variant type, in the list's order, as a
                // list; it ends a path (regmap_check.py). A qualified type matches a qualified "$type" whole (the live source's;
                // another namespace's type of the same last name is not it), else by last names (a tree's briefs)
                if (e + 1 != path.size()) return *why = "\"[" + in + "]\" ends a path", false;
                const std::string want = lc(in.substr(0, in.size() - 2));
                const std::string want_last = want.rfind("::") == std::string::npos ? want : want.substr(want.rfind("::") + 2);
                json all = json::array();
                for (const auto& el : *cur) {
                    if (!el.is_object() || !el.contains("$type") || !el["$type"].is_string()) continue;
                    const std::string t = lc(el["$type"].get<std::string>());
                    const bool both = t.find("::") != std::string::npos && want.find("::") != std::string::npos;
                    const std::string t_last = t.rfind("::") == std::string::npos ? t : t.substr(t.rfind("::") + 2);
                    if (both ? t == want : t_last == want_last) all.push_back(el);
                }
                *out = std::move(all);
                return true;
            }
            if (!in.empty() && !std::isdigit(static_cast<unsigned char>(in[0]))) {
                // [<Type>#<k>] / [<Type>]: the k-th element of that variant type (a tree gives a variant as {"$type": <its name>,
                // ...}; the type is named qualified or by its last part, kiln.gamedata's grammar)
                const size_t h = in.find('#');
                std::string want = in.substr(0, h);
                if (const size_t ns = want.rfind("::"); ns != std::string::npos) want = want.substr(ns + 2);
                char* nend = nullptr;
                const unsigned long nth = h == std::string::npos ? 0 : std::strtoul(in.c_str() + h + 1, &nend, 10);
                if (h != std::string::npos && (h + 1 == in.size() || !nend || *nend)) return *why = "\"[" + in + "]\": <Type>#<index>", false;
                const json* found = nullptr;
                unsigned long seen = 0;
                for (const auto& el : *cur) {
                    if (!el.is_object() || !el.contains("$type") || !el["$type"].is_string()) continue;
                    std::string t = el["$type"].get<std::string>();
                    if (const size_t ns = t.rfind("::"); ns != std::string::npos) t = t.substr(ns + 2);
                    if (lc(t) != lc(want) || seen++ != nth) continue;
                    found = &el;
                    break;
                }
                if (!found) return *why = path.substr(0, i) + " has no " + in, false;
                cur = found;
                i = e + 1;
                first = false;
                continue;
            }
            char* end = nullptr;
            const unsigned long n = std::strtoul(in.c_str(), &end, 10);
            if (in.empty() || !end || *end) return *why = "\"[" + in + "]\": an index", false;
            if (n >= cur->size()) return *why = path.substr(0, i) + " has " + std::to_string(cur->size()) + " element(s), not " + in, false;
            cur = &(*cur)[n];
            i = e + 1;
            first = false;
            continue;
        }
        size_t e = i;
        while (e < path.size() && path[e] != '.' && path[e] != '[') ++e;
        const std::string name = path.substr(i, e - i);
        const json* next = member_ci(*cur, name);
        if (!next && first && tmpl && cur->is_object()) {
            const size_t h = name.find('#');
            const std::string want = lc(name.substr(0, h));
            const unsigned long nth = h == std::string::npos ? 0 : std::strtoul(name.c_str() + h + 1, nullptr, 10);
            const json* comps = member_ci(*cur, "components");
            unsigned long seen = 0;
            if (comps && comps->is_array())
                for (const auto& c : *comps)
                    if (c.is_object() && c.contains("$type") && c["$type"].is_string() && lc(c["$type"].get<std::string>()) == want && seen++ == nth) {
                        next = &c;
                        break;
                    }
        }
        if (!next) return *why = (path.substr(0, i).empty() ? std::string("the entry") : path.substr(0, i)) + " has no member " + name, false;
        cur = next;
        i = e;
        first = false;
    }
    *out = *cur;
    return true;
}

// Non-copying variant of jwalk for paths without a "#*]" filter: returns a pointer into root, or nullptr + *why.
const json* jwalk_ptr(const json& root, const std::string& path, bool tmpl, std::string* why) {
    const json* cur = &root;
    size_t i = 0;
    bool first = true;
    while (i < path.size()) {
        if (path[i] == '.') {
            ++i;
            continue;
        }
        if (path[i] == '[') {
            const size_t e = path.find(']', i);
            if (e == std::string::npos) return *why = "\"[\" without \"]\" in " + path, nullptr;
            const std::string in = path.substr(i + 1, e - i - 1);
            if (!cur->is_array()) return *why = path.substr(0, i) + " is not a list", nullptr;
            if (!in.empty() && !std::isdigit(static_cast<unsigned char>(in[0])) && in.size() > 2 && in.compare(in.size() - 2, 2, "#*") == 0) {
                if (e + 1 != path.size()) *why = "\"[" + in + "]\" ends a path";
                return nullptr;  // caller uses jwalk for filtered lists
            }
            if (!in.empty() && !std::isdigit(static_cast<unsigned char>(in[0]))) {
                const size_t h = in.find('#');
                std::string want = in.substr(0, h);
                if (const size_t ns = want.rfind("::"); ns != std::string::npos) want = want.substr(ns + 2);
                char* nend = nullptr;
                const unsigned long nth = h == std::string::npos ? 0 : std::strtoul(in.c_str() + h + 1, &nend, 10);
                if (h != std::string::npos && (h + 1 == in.size() || !nend || *nend)) return *why = "\"[" + in + "]\": <Type>#<index>", nullptr;
                const json* found = nullptr;
                unsigned long seen = 0;
                for (const auto& el : *cur) {
                    if (!el.is_object() || !el.contains("$type") || !el["$type"].is_string()) continue;
                    std::string t = el["$type"].get<std::string>();
                    if (const size_t ns = t.rfind("::"); ns != std::string::npos) t = t.substr(ns + 2);
                    if (lc(t) != lc(want) || seen++ != nth) continue;
                    found = &el;
                    break;
                }
                if (!found) return *why = path.substr(0, i) + " has no " + in, nullptr;
                cur = found;
                i = e + 1;
                first = false;
                continue;
            }
            char* end = nullptr;
            const unsigned long n = std::strtoul(in.c_str(), &end, 10);
            if (in.empty() || !end || *end) return *why = "\"[" + in + "]\": an index", nullptr;
            if (n >= cur->size()) return *why = path.substr(0, i) + " has " + std::to_string(cur->size()) + " element(s), not " + in, nullptr;
            cur = &(*cur)[n];
            i = e + 1;
            first = false;
            continue;
        }
        size_t e = i;
        while (e < path.size() && path[e] != '.' && path[e] != '[') ++e;
        const std::string name = path.substr(i, e - i);
        const json* next = member_ci(*cur, name);
        if (!next && first && tmpl && cur->is_object()) {
            const size_t h = name.find('#');
            const std::string want = lc(name.substr(0, h));
            const unsigned long nth = h == std::string::npos ? 0 : std::strtoul(name.c_str() + h + 1, nullptr, 10);
            const json* comps = member_ci(*cur, "components");
            unsigned long seen = 0;
            if (comps && comps->is_array())
                for (const auto& c : *comps)
                    if (c.is_object() && c.contains("$type") && c["$type"].is_string() && lc(c["$type"].get<std::string>()) == want && seen++ == nth) {
                        next = &c;
                        break;
                    }
        }
        if (!next) return *why = (path.substr(0, i).empty() ? std::string("the entry") : path.substr(0, i)) + " has no member " + name, nullptr;
        cur = next;
        i = e;
        first = false;
    }
    return cur;
}

// A component kind's name compared the way the template view derives it (its type's last name in lower camel case over letters
// and digits): letters and digits only, without case ("InventoryCraftingStock", "inventoryCraftingStock" -> "inventorycraftingstock").
std::string kind_key(const std::string& name) {
    std::string out;
    for (const char ch : name)
        if (std::isalnum(static_cast<unsigned char>(ch))) out.push_back(static_cast<char>(std::tolower(static_cast<unsigned char>(ch))));
    return out;
}

bool is_none_ref(const json& j) {
    if (!j.is_string()) return true;
    const std::string s = j.get<std::string>();
    return s.empty() || s == "none" || s == "00000000-0000-0000-0000-000000000000";
}

bool number_of(const json& j, double* out) {
    if (j.is_number()) return *out = j.get<double>(), true;
    if (j.is_boolean()) return *out = j.get<bool>() ? 1.0 : 0.0, true;
    return false;
}

// A 32-bit id as a decoded tree may give it: a number, or a struct with one value ({"value": n}, a node or table id).
bool id_of(const json& j, double* out) {
    if (j.is_object() && j.size() == 1) return id_of(j.begin().value(), out);
    return j.is_number_integer() || j.is_number_unsigned() ? (*out = j.get<double>(), true) : false;
}

// rel322: whether path asks for a member's own bytes (it ends with kRawBytes): *member the member's path.
bool raw_path(const std::string& path, std::string* member) {
    const size_t n = std::strlen(kRawBytes);
    if (path.size() <= n || path.compare(path.size() - n, n, kRawBytes) != 0) return false;
    return *member = path.substr(0, path.size() - n), true;
}
// The member's own bytes as a JSON array of byte values, from the copied resource bytes (data, len) the node at lies in (their root's
// span: rbytes::span's offset is from their start). false + *why: no single member there, outside them, or wider than a live slot.
bool raw_member(const void* data, size_t len, const rbytes::Node& at, const std::string& path, json* out, std::string* why) {
    size_t off = 0, n = 0;
    if (!rbytes::span(at, path, &off, &n, why)) return false;
    if (n > liveconv::kMaxBytes) return *why = path + ": " + std::to_string(n) + " bytes, more than a raw read gives", false;
    if (off > len || n > len - off) return *why = path + ": outside the resource's bytes", false;
    const uint8_t* bytes = static_cast<const uint8_t*>(data);
    *out = json::array();
    for (size_t i = 0; i < n; ++i) out->push_back(bytes[off + i]);
    return true;
}

// ---- the live bytes ----
class LiveSource final : public Source {
   public:
    LiveSource(kiln::boot_view::BaseView& view, Lister list) : view_(view), list_(std::move(list)) {}
    const char* name() const override { return view_.source(); }

    bool list(const std::string& type, std::vector<KilnAssetKey>* out, std::string* why) override {
        out->clear();
        if (released_) return *why = "the model's reads are over", false;
        if (!list_ || !list_(kiln::boot_gd::fnv1a32(type), out)) return *why = "the game's resources of " + type + " cannot be listed", false;
        return true;
    }
    bool count(const Place& p, size_t* n, std::string* why) override {
        rbytes::Node root;
        const std::vector<rbytes::Node>* els = nullptr;
        if (!root_of(p, &root, &els, why)) return false;
        *n = els ? els->size() : 0;
        return true;
    }
    bool member(const Place& p, const std::string& path, json* out, std::string* why) override {
        rbytes::Node root;
        if (!place_node(p, &root, why)) return false;
        if (std::string m; raw_path(path, &m)) {
            const std::string* b = nullptr;
            return load(p.key, p.type, &b, why) && raw_member(b->data(), b->size(), root, m, out, why);
        }
        // dev.32.2: "<list>[<Type>#*]" (every event of a kind): match variant headers first so non-matching events are never decoded
        // to JSON; fall back to member_typed + jwalk only for non-variant lists
        if (path.size() > 3 && path.compare(path.size() - 3, 3, "#*]") == 0) {
            const size_t open = path.rfind('[');
            if (open == std::string::npos) return *why = path + ": missing [", false;
            const std::string list_path = path.substr(0, open);
            const std::string type_sel = path.substr(open + 1, path.size() - open - 4);
            const int rc = rbytes::member_variants(root, list_path, type_sel, out, why);
            if (rc == 1) return true;
            if (rc == 0) return false;
            json list;
            if (!rbytes::member_typed(root, list_path, &list, why)) return false;
            if (!list.is_array()) return *why = list_path + " is not a list here", false;
            return jwalk(list, path.substr(open), false, out, why);
        }
        return rbytes::member(root, path, out, why);
    }
    bool has_member(const Place& p, const std::string& path, std::string* why) override {
        if ((path.size() > 3 && path.compare(path.size() - 3, 3, "#*]") == 0) ||
            (path.size() > std::strlen(kRawBytes) && path.compare(path.size() - std::strlen(kRawBytes), std::strlen(kRawBytes), kRawBytes) == 0)) {
            json j;
            return member(p, path, &j, why);
        }
        rbytes::Node root;
        if (!place_node(p, &root, why)) return false;
        return rbytes::has(root, path, why);
    }
    bool list_size(const Place& p, const std::string& path, size_t* n, std::string* why) override {
        if (path.size() > 3 && path.compare(path.size() - 3, 3, "#*]") == 0) {
            json j;
            if (!member(p, path, &j, why) || !j.is_array()) return false;
            *n = j.size();
            return true;
        }
        rbytes::Node root;
        if (!place_node(p, &root, why)) return false;
        return rbytes::list_size(root, path, n, why);
    }
    EnumLookup enum_names(const Place& p, const std::string& path, std::vector<std::string>* out) override {
        rbytes::Node root;
        std::string why;
        if (!place_node(p, &root, &why)) return EnumLookup::NotEnum;
        return rbytes::enum_names(root, path, out) ? EnumLookup::Enum : EnumLookup::NotEnum;
    }
    std::string digest() override { return released_ ? digest_ : view_.digest(); }
    void release() override {
        if (released_) return;
        digest_ = view_.digest();
        released_ = true;
        view_.release();
        last_bytes_ = nullptr;
        last_type_ = nullptr;
        last_arr_ = nullptr;
        arrays_.clear();
        types_.clear();
        hashes_.clear();
        bytes_.clear();
    }
    std::vector<std::pair<KilnAssetKey, std::string>> keys_read() const override { return read_; }
    bool touch(const KilnAssetKey& key, const std::string& type, std::string* why) override {
        const std::string* b = nullptr;
        return load(key, type, &b, why);
    }
    bool resource_hash(const KilnAssetKey& key, const std::string& type, std::array<uint8_t, 32>* out, std::string* why) override {
        const std::string* b = nullptr;
        if (!load(key, type, &b, why)) return false;
        const AssetKey k = asset_key(key);
        if (const auto it = hashes_.find(k); it != hashes_.end()) return *out = it->second, true;
        const auto sha = kiln::boot_gd::sha256(*b);
        hashes_.emplace(k, sha);
        *out = sha;
        return true;
    }

   private:
    struct CachedType {
        const void* ptr = nullptr;
        size_t size = 0;
        bool tmpl = false;
    };
    bool load(const KilnAssetKey& key, const std::string& type, const std::string** b, std::string* why) {
        if (released_) return *why = "the model's reads are over", false;
        const AssetKey k = asset_key(key);
        if (last_bytes_ && k == last_key_) return *b = last_bytes_, true;
        if (const auto it = bytes_.find(k); it != bytes_.end()) {
            last_key_ = k, last_bytes_ = &it->second;
            return *b = last_bytes_, true;
        }
        std::string data, w;
        const KilnResult rc = view_.bytes(key, kMaxResource, &data, &w);
        if (rc != KILN_OK) return *why = w.empty() ? "the resource cannot be read" : w, false;
        auto& stored = bytes_.emplace(k, std::move(data)).first->second;
        read_.emplace_back(key, type);
        last_key_ = k, last_bytes_ = &stored;
        return *b = last_bytes_, true;
    }
    const CachedType* type_of(const std::string& type, std::string* why) {
        if (last_type_ && type == last_type_name_) return last_type_;
        if (const auto it = types_.find(type); it != types_.end()) {
            last_type_name_ = type, last_type_ = &it->second;
            return last_type_;
        }
        const void* ptr = nullptr;
        size_t sz = 0;
        if (!rbytes::root_type(type, &ptr, &sz, why)) return nullptr;
        auto& stored = types_.emplace(type, CachedType{ptr, sz, type == "keen::ecs::TemplateResource"}).first->second;
        last_type_name_ = type, last_type_ = &stored;
        return last_type_;
    }
    bool root_of(const Place& p, rbytes::Node* root, const std::vector<rbytes::Node>** els, std::string* why) {
        const std::string* b = nullptr;
        if (!load(p.key, p.type, &b, why)) return false;
        const CachedType* ct = type_of(p.type, why);
        if (!ct || !rbytes::root_with_type(b->data(), b->size(), ct->ptr, ct->size, ct->tmpl, p.type, root, why)) return false;
        *els = nullptr;
        if (p.array.empty()) return true;
        const AssetKey ak = asset_key(p.key);
        if (last_arr_ && ak == last_arr_key_ && p.array == last_arr_name_) {
            *els = last_arr_;
            return true;
        }
        const ArrayKey full{ak, p.array};
        auto it = arrays_.find(full);
        if (it == arrays_.end()) {
            std::vector<rbytes::Node> nodes;
            if (!rbytes::elements(*root, p.array, &nodes, why)) return false;
            it = arrays_.emplace(full, std::move(nodes)).first;
        }
        last_arr_key_ = ak, last_arr_name_ = p.array, last_arr_ = &it->second;
        *els = last_arr_;
        return true;
    }
    bool place_node(const Place& p, rbytes::Node* root, std::string* why) {
        const std::vector<rbytes::Node>* els = nullptr;
        if (!root_of(p, root, &els, why)) return false;
        if (p.element >= 0) {
            if (!els || static_cast<size_t>(p.element) >= els->size()) return *why = p.array + "[" + std::to_string(p.element) + "] is not there", false;
            *root = (*els)[static_cast<size_t>(p.element)];
        }
        return true;
    }

    kiln::boot_view::BaseView& view_;
    Lister list_;
    bool released_ = false;
    std::string digest_;
    std::unordered_map<AssetKey, std::string, AssetKeyHash> bytes_;             // key -> the bytes (pointer-stable)
    std::unordered_map<AssetKey, std::array<uint8_t, 32>, AssetKeyHash> hashes_;
    std::unordered_map<std::string, CachedType> types_;                         // type name -> resolved gd::TType
    std::unordered_map<ArrayKey, std::vector<rbytes::Node>, ArrayKeyHash> arrays_;  // (key, array) -> its elements
    AssetKey last_key_{};
    const std::string* last_bytes_ = nullptr;
    std::string last_type_name_;
    const CachedType* last_type_ = nullptr;
    AssetKey last_arr_key_{};
    std::string last_arr_name_;
    const std::vector<rbytes::Node>* last_arr_ = nullptr;
    std::vector<std::pair<KilnAssetKey, std::string>> read_;  // every key read, in order, with its type
};

// ---- decoded trees ----
class TreeSource final : public Source {
   public:
    TreeSource(kiln::boot_view::BaseView& view, TreeLister list) : view_(view), list_(std::move(list)) {}
    const char* name() const override { return view_.source(); }
    bool list(const std::string& type, std::vector<KilnAssetKey>* out, std::string* why) override {
        out->clear();
        if (released_) return *why = "the model's reads are over", false;
        return list_ && list_(type, out, why);
    }
    bool count(const Place& p, size_t* n, std::string* why) override {
        const json* v = nullptr;
        if (!value_of(p, &v, why)) return false;
        json held;
        const json* a = array_at(*v, p.array, &held);
        if (!a || !a->is_array()) return *why = p.array + " is not a list here", false;
        *n = a->size();
        return true;
    }
    bool member(const Place& p, const std::string& path, json* out, std::string* why) override {
        const json* v = nullptr;
        if (!value_of(p, &v, why)) return false;
        bool tmpl = p.type == "keen::ecs::TemplateResource";
        json held;
        if (p.element >= 0) {
            const json* a = array_at(*v, p.array, &held);
            if (!a || !a->is_array() || static_cast<size_t>(p.element) >= a->size()) return *why = p.array + "[" + std::to_string(p.element) + "] is not there", false;
            v = &(*a)[static_cast<size_t>(p.element)];
            tmpl = false;
        }
        if (path.empty()) return *out = *v, true;
        return jwalk(*v, path, tmpl, out, why);
    }
    bool has_member(const Place& p, const std::string& path, std::string* why) override {
        if (path.size() > 3 && path.compare(path.size() - 3, 3, "#*]") == 0) {
            json j;
            return member(p, path, &j, why);
        }
        const json* v = nullptr;
        if (!value_of(p, &v, why)) return false;
        bool tmpl = p.type == "keen::ecs::TemplateResource";
        json held;
        if (p.element >= 0) {
            const json* a = array_at(*v, p.array, &held);
            if (!a || !a->is_array() || static_cast<size_t>(p.element) >= a->size()) return *why = p.array + "[" + std::to_string(p.element) + "] is not there", false;
            v = &(*a)[static_cast<size_t>(p.element)];
            tmpl = false;
        }
        if (path.empty()) return true;
        return jwalk_ptr(*v, path, tmpl, why) != nullptr;
    }
    bool list_size(const Place& p, const std::string& path, size_t* n, std::string* why) override {
        if (path.size() > 3 && path.compare(path.size() - 3, 3, "#*]") == 0) {
            json j;
            if (!member(p, path, &j, why) || !j.is_array()) return false;
            *n = j.size();
            return true;
        }
        const json* v = nullptr;
        if (!value_of(p, &v, why)) return false;
        bool tmpl = p.type == "keen::ecs::TemplateResource";
        json held;
        if (p.element >= 0) {
            const json* a = array_at(*v, p.array, &held);
            if (!a || !a->is_array() || static_cast<size_t>(p.element) >= a->size()) return *why = p.array + "[" + std::to_string(p.element) + "] is not there", false;
            v = &(*a)[static_cast<size_t>(p.element)];
            tmpl = false;
        }
        const json* target = path.empty() ? v : jwalk_ptr(*v, path, tmpl, why);
        if (!target || !target->is_array()) return false;
        *n = target->size();
        return true;
    }
    std::string digest() override { return released_ ? digest_ : view_.digest(); }
    void release() override {
        if (released_) return;
        digest_ = view_.digest();
        released_ = true;
        view_.release();
        last_val_ = nullptr;
        hashes_.clear();
        values_.clear();
    }
    std::vector<std::pair<KilnAssetKey, std::string>> keys_read() const override { return read_; }
    bool touch(const KilnAssetKey& key, const std::string& type, std::string* why) override {
        const json* v = nullptr;
        return value_of(Place{key, type, "", -1}, &v, why);
    }
    bool resource_hash(const KilnAssetKey& key, const std::string& type, std::array<uint8_t, 32>* out, std::string* why) override {
        const json* v = nullptr;
        if (!value_of(Place{key, type, "", -1}, &v, why)) return false;
        const AssetKey k = asset_key(key);
        if (const auto it = hashes_.find(k); it != hashes_.end()) return *out = it->second, true;
        const auto sha = kiln::boot_gd::sha256(v->dump());
        hashes_.emplace(k, sha);
        *out = sha;
        return true;
    }

   private:
    // an entry source's array member, a member of a member too ("mapMarkers.values", 0.2.0-dev.32.2), as the live bytes resolve it
    static const json* array_at(const json& v, const std::string& array, json* held) {
        if (array.find('.') == std::string::npos) return member_ci(v, array);
        std::string why;
        if (const json* p = jwalk_ptr(v, array, false, &why)) return p;
        return jwalk(v, array, false, held, &why) ? held : nullptr;
    }
    bool value_of(const Place& p, const json** v, std::string* why) {
        if (released_) return *why = "the model's reads are over", false;
        const AssetKey k = asset_key(p.key);
        if (last_val_ && k == last_key_) return *v = last_val_, true;
        if (const auto it = values_.find(k); it != values_.end()) {
            last_key_ = k, last_val_ = &it->second;
            return *v = last_val_, true;
        }
        const std::string q = bootview_query(p.key);
        std::string text, w;
        size_t cap = 1u << 16;
        for (int tries = 0; tries < 4; ++tries) {
            size_t required = 0, value_bytes = 0;
            const KilnResult rc = view_.tree(q, cap, kMaxResource, UINT64_MAX, &text, &required, &value_bytes, &w);
            if (rc == KILN_ERR_BUFFER_TOO_SMALL && required > cap && required <= kMaxResource + 1) {
                cap = required;
                continue;
            }
            if (rc == KILN_ERR_NOT_FOUND) return *why = "not in the game data", false;
            if (rc != KILN_OK) return *why = w.empty() ? "the view cannot read it" : w, false;
            json j = json::parse(text, nullptr, false);
            if (!j.is_object() || !j.contains("value")) return *why = "the view's answer holds no value", false;
            auto& stored = values_.emplace(k, std::move(j["value"])).first->second;
            read_.emplace_back(p.key, p.type);
            last_key_ = k, last_val_ = &stored;
            return *v = last_val_, true;
        }
        return *why = "the resource's value kept growing while it was read", false;
    }
    static std::string bootview_query(const KilnAssetKey& k) {
        char hash[9];
        std::snprintf(hash, sizeof hash, "%08x", static_cast<unsigned>(k.type));
        return "resource:" + guid_text(k.guid) + "/" + hash + "/" + std::to_string(k.part);
    }

    kiln::boot_view::BaseView& view_;
    TreeLister list_;
    bool released_ = false;
    std::string digest_;
    std::unordered_map<AssetKey, json, AssetKeyHash> values_;
    std::unordered_map<AssetKey, std::array<uint8_t, 32>, AssetKeyHash> hashes_;
    AssetKey last_key_{};
    const json* last_val_ = nullptr;
    std::vector<std::pair<KilnAssetKey, std::string>> read_;
};

// The entry sources of the registries outside the schema that R1's references name (P1-PLAN 9.2: "templates", "perks",
// "inputCategories"); their ids follow the same rules. Stations have their own schema and regmap since dev.32.
const map::EntrySource* builtin(const std::string& r) {
    static const map::EntrySource templates = [] {
        map::EntrySource s;
        s.kind = map::EntryKind::Resource, s.resource_type = "keen::ecs::TemplateResource", s.name = "name", s.unnamed = "template_%.8s";
        return s;
    }();
    static const map::EntrySource perks = [] {
        map::EntrySource s;
        s.kind = map::EntryKind::Resource, s.resource_type = "keen::Perk", s.name = "debugName", s.unnamed = "perk_%.8s";
        return s;
    }();
    static const map::EntrySource categories = [] {
        map::EntrySource s;
        s.kind = map::EntryKind::Array, s.resource_type = "keen::RecipeRegistryResource", s.array = "inputCategories", s.name = "debugName",
        s.id = "inputCategoryId", s.unnamed = "category_%08x";
        return s;
    }();
    if (r == "templates") return &templates;
    if (r == "perks") return &perks;
    if (r == "inputCategories") return &categories;
    return nullptr;
}

// An impactConfig row's config "shown" (perks.value): the entry's one configuration of a whole-number or a fractional type,
// the value its tooltip row shows (the config's id differs per entry). Types by their name without namespaces.
bool shown_config_type(const std::string& brief) { return brief == "Sint32ImpactConfig" || brief == "FloatImpactConfig"; }

// Kiln's names of the impact configurations the regmap's impactConfig rows name, as the game's config ids (identifiers of
// Kiln's translation layer, docs/kiln/services/gamedata.md).
std::string config_path(const std::string& config) {
    static const std::map<std::string, uint32_t> ids = {{"StaminaCost", 0x727d7f78u}, {"ManaCost", 0xaf236eceu}};
    const auto it = ids.find(config);
    if (it == ids.end()) return config;
    char b[16];
    std::snprintf(b, sizeof b, "0x%08x", static_cast<unsigned>(it->second));
    return b;
}

std::optional<std::string> kiln_enum(const map::Row& row, const json& j) {
    if (!j.is_string()) return std::nullopt;
    const std::string g = lc(j.get<std::string>());
    for (const auto& [k, v] : row.values)
        if (!v.empty() && lc(v) == g) return k;
    if (row.values.empty() && is_raw_field(row.field)) return j.get<std::string>();
    return std::nullopt;
}

std::optional<Value> scalar(const FieldSpec& f, FieldType type, const json& j, std::string* why) {
    double d = 0;
    switch (type) {
        case FieldType::Int:
            if (!number_of(j, &d)) return *why = "not a number: " + j.dump(), std::nullopt;
            return Value::integer(static_cast<int64_t>(std::llround(d)));
        case FieldType::Float:
            if (!number_of(j, &d)) return *why = "not a number: " + j.dump(), std::nullopt;
            return Value::number(d);
        case FieldType::Bool:
            if (!number_of(j, &d)) return *why = "not a bool: " + j.dump(), std::nullopt;
            return Value::boolean(d != 0);
        default: break;
    }
    (void)f;
    return *why = "not a plain value", std::nullopt;
}

// Any decoded value as a Kiln value, by its JSON shape (a raw map's read-only kinds: a scaled config, another kind).
Value plain_value(const json& j) {
    if (j.is_boolean()) return Value::boolean(j.get<bool>());
    if (j.is_number_integer() || j.is_number_unsigned()) return Value::integer(j.is_number_unsigned() ? static_cast<int64_t>(j.get<uint64_t>()) : j.get<int64_t>());
    if (j.is_number()) return Value::number(j.get<double>());
    if (j.is_string()) return Value::text(j.get<std::string>());
    if (j.is_array()) {
        std::vector<Value> out;
        for (const json& x : j) out.push_back(plain_value(x));
        return Value::of_list(std::move(out));
    }
    if (j.is_object()) {
        std::vector<std::pair<std::string, Value>> leaves;
        for (auto it = j.begin(); it != j.end(); ++it) leaves.emplace_back(it.key(), plain_value(it.value()));
        std::sort(leaves.begin(), leaves.end(), [](const auto& a, const auto& b) { return a.first < b.first; });
        Value v;
        v.kind = Value::Struct;
        for (auto& [k, x] : leaves) v.keys.push_back(k), v.list.push_back(std::move(x));
        return v;
    }
    return Value{};
}

// One config of a raw map (dev.32 R2d) as its cell {kind, value[, values]}: the config's own kind on this entry, from its type
// (the model's id-keyed form, model_bytes.cpp: {"$config": <type>, "value": ..., "$values": [an enum's names], "$scaled": true}).
Value config_cell(const json& cfg) {
    std::string brief = cfg.contains("$config") && cfg["$config"].is_string() ? cfg["$config"].get<std::string>() : "";
    if (const size_t ns = brief.rfind("::"); ns != std::string::npos) brief = brief.substr(ns + 2);
    const json v = cfg.contains("value") ? cfg["value"] : json();
    std::string kind = "other";
    Value value = plain_value(v);
    std::vector<Value> values;
    double d = 0;
    if (cfg.value("$scaled", false)) kind = "scaled";
    else if (cfg.contains("$values") && cfg["$values"].is_array() && v.is_string()) {
        kind = "enum";
        for (const json& n : cfg["$values"])
            if (n.is_string()) values.push_back(Value::text(n.get<std::string>()));
    } else if ((brief == "Sint32ImpactConfig" || brief == "Uint32ImpactConfig") && number_of(v, &d)) {
        kind = brief[0] == 'S' ? "sint32" : "uint32", value = Value::integer(static_cast<int64_t>(std::llround(d)));
    } else if (brief == "FloatImpactConfig" && number_of(v, &d)) kind = "float", value = Value::number(d);
    else if (brief == "TimeImpactConfig" && number_of(v, &d)) kind = "time", value = Value::number(d);  // seconds, as every time
    else if (brief == "BoolImpactConfig" && number_of(v, &d)) kind = "bool", value = Value::boolean(d != 0);
    else if (v.is_string()) kind = "reference";
    Value c;
    c.kind = Value::Struct;
    c.keys = {"kind", "value"};
    c.list = {Value::text(kind), std::move(value)};
    if (kind == "enum") c.keys.push_back("values"), c.list.push_back(Value::of_list(std::move(values)));
    return c;
}

FieldSpec element_spec(const FieldSpec& f) {
    FieldSpec e = f;
    e.type = f.element;
    return e;
}

}  // namespace

std::unique_ptr<Source> live_source(kiln::boot_view::BaseView& view, Lister list) { return std::make_unique<LiveSource>(view, std::move(list)); }
std::unique_ptr<Source> tree_source(kiln::boot_view::BaseView& view, TreeLister list) { return std::make_unique<TreeSource>(view, std::move(list)); }

// ---- lore notes ----
namespace {
// A LocaTagReference as decoded (its GUID as text) -> the loca tag the game looks up: FNV-1a 32 of the 16 bytes. 0: none.
uint32_t reference_tag(const json& j) {
    uint8_t g[16];
    return !is_none_ref(j) && guid_parse(j.get<std::string>(), g) ? fnv1a(g, 16) : 0;
}
}  // namespace

bool lore_notes(Source& src, const map::Aliases& aliases, std::vector<LoreNote>* out, std::vector<Place>* places,
                std::vector<std::string>* notes, std::string* why) {
    static const std::string kJournal = "keen::JournalRegistryResource", kTemplate = "keen::ecs::TemplateResource";
    out->clear();
    if (places) places->clear();
    std::vector<KilnAssetKey> keys;
    if (!src.list(kJournal, &keys, why)) return false;
    if (keys.empty()) return *why = "the game data has no " + kJournal, false;
    const KilnAssetKey journal = keys[0];
    std::vector<Place> at;
    std::vector<map::GameEntry> game;
    std::set<uint32_t> nums;
    std::set<std::pair<uint32_t, uint32_t>> pairs;  // the journal's (title, body) tags
    std::string w;
    auto number = [&](const Place& p, const char* member, uint32_t* v) {
        json j;
        double n = 0;
        if (!src.member(p, member, &j, &w) || !id_of(j, &n)) return *why = kJournal + " " + p.array + " has no " + member + ": " + w, false;
        return *v = static_cast<uint32_t>(n), true;
    };
    size_t collections = 0;
    if (!src.count(Place{journal, kJournal, "collections", -1}, &collections, why)) return false;
    for (size_t c = 0; c < collections; ++c) {
        const Place coll{journal, kJournal, "collections", static_cast<int32_t>(c)};
        json tutorial;
        double is_tutorial = 0;
        if (!src.member(coll, "isTutorial", &tutorial, &w) || !number_of(tutorial, &is_tutorial))
            return *why = kJournal + " collections has no isTutorial: " + w, false;
        uint32_t category = 0, collection = 0, collection_tag = 0;
        if (!number(coll, "loreCategory", &category)) return false;
        if (is_tutorial != 0 || category == 0) continue;
        if (!number(coll, "entryId", &collection) || !number(coll, "name", &collection_tag)) return false;
        const std::string pages = "collections[" + std::to_string(c) + "].entries";
        size_t n = 0;
        if (!src.count(Place{journal, kJournal, pages, -1}, &n, why)) return false;
        for (size_t i = 0; i < n; ++i) {
            const Place page{journal, kJournal, pages, static_cast<int32_t>(i)};
            LoreNote note;
            note.journal = true;
            note.category_id = category, note.collection_id = collection, note.collection_tag = collection_tag;
            note.page_index = static_cast<uint32_t>(i);
            if (!number(page, "entryId", &note.num) || !number(page, "name", &note.title_tag) || !number(page, "text", &note.text_tag))
                return false;
            if (!note.num || !nums.insert(note.num).second) {
                if (notes) notes->push_back("lore: a journal page without an id of its own is left out");
                continue;
            }
            pairs.emplace(note.title_tag, note.text_tag);
            char name[24];
            std::snprintf(name, sizeof name, "lore_%08x", static_cast<unsigned>(note.num));
            game.push_back({"", name, note.num, {}});
            out->push_back(std::move(note));
            at.push_back(page);
        }
    }
    // the notes that are only objects in the world (plaques, signposts, riddles): the journal holds no page with their pair
    keys.clear();
    if (!src.list(kTemplate, &keys, why)) return false;
    struct World {
        std::string name;
        LoreNote note;
        Place place;
    };
    std::vector<World> world;
    for (const KilnAssetKey& k : keys) {
        const Place p{k, kTemplate, "", -1};
        if (!src.has_member(p, "LoreReading", &w)) continue;
        json title, body, name;
        World one;
        one.place = p;
        if (src.member(p, "LoreReading.entryName", &title, &w)) one.note.title_tag = reference_tag(title);
        if (src.member(p, "LoreReading.description", &body, &w)) one.note.text_tag = reference_tag(body);
        if (!one.note.title_tag && !one.note.text_tag) continue;
        one.note.guid = lc(guid_text(k.guid));
        // an object of a journal page is that page's note; a build that pins the object's id keeps it (the journal got the page later)
        if (pairs.count({one.note.title_tag, one.note.text_tag}) && !aliases.pinned.count("lore|" + one.note.guid)) continue;
        one.note.num = fnv1a(k.guid, 16);
        const std::string given = src.member(p, "name", &name, &w) && name.is_string() ? lc(name.get<std::string>()) : "";
        one.name = "lore_" + (given.empty() ? one.note.guid.substr(0, 8) : given);
        world.push_back(std::move(one));
    }
    std::sort(world.begin(), world.end(), [](const World& a, const World& b) {
        return a.name != b.name ? a.name < b.name : a.note.guid < b.note.guid;
    });
    for (World& one : world) {
        if (!nums.insert(one.note.num).second) {
            if (notes) notes->push_back("lore: " + one.name + " has a journal page's number; it is left out");
            continue;
        }
        game.push_back({one.note.guid, one.name, one.note.num, {}});
        out->push_back(std::move(one.note));
        at.push_back(one.place);
    }
    map::EntrySource source;
    source.unnamed = "lore_%08x";
    const std::vector<std::string> ids = map::assign_ids("lore", source, aliases, game, nullptr, notes);
    for (size_t i = 0; i < out->size() && i < ids.size(); ++i) (*out)[i].id = lc(ids[i]);
    if (places) *places = std::move(at);
    return true;
}

// ---- the decoder ----
std::optional<Value> decode(const map::RegistryMap& reg, const map::Row& row, const FieldSpec& f, const MemberFn& get, const RefFn& refs,
                            const std::map<std::string, double>& balance, std::string* why, const std::string& side) {
    auto at = [&](size_t i, json* out) {
        if (i >= row.paths.size()) return *why = "the row has no path " + std::to_string(i), false;
        return get(row.paths[i], out, why);
    };
    auto ref_of = [&](const std::string& registry, const json& num, const json& guid) -> Value {
        double n = 0;
        const bool has_num = number_of(num, &n) && n != 0;
        const std::string g = is_none_ref(guid) ? std::string() : lc(guid.get<std::string>());
        if (!has_num && g.empty()) return Value{};
        if (refs)
            if (auto id = refs(registry, g, has_num ? static_cast<uint32_t>(n) : 0)) return Value::text(*id);
        return Value{};  // names no entry this model knows: null, never a dangling id
    };
    const std::string& c = row.conv;
    json a, b;
    // G11b: a Kiln-valued row (items.toolWear) names no game member: its base is the game's own one-point debit
    if (c == "toolWear") return Value::integer(1);
    // attr-gear: items.attackSpeed (Kiln's value, kiln.combat's per-item action speed): every item's base is the game's own speed, 1
    if (c == "actionSpeed") return Value::number(1);
    // dev.33.37: creatures.visibilityRange (Kiln's value, kiln.world.relevance): 0 means the game's own rule
    if (c == "visibilityRange") return Value::number(0);
    // 1.0: fishing.catchCountFactor (Kiln's value, kiln.fishing): the game's own count is 1
    if (c == "fishingCatchCount") return Value::number(1);
    // attr-gear: a tooltip row alone (items.attackSpeedShown): the item's row with the row's loca id, its number as the value it
    // shows (Duration: ms in the row, seconds in Kiln); an item without that row has no value of it (null)
    if (c == "tooltipRow") {
        if (row.paths.empty() || !row.row_loca) return *why = "the row names no tooltip row", std::nullopt;
        if (!get(row.paths[0], &a, why)) return std::nullopt;
        if (!a.is_array()) return *why = "the tooltip rows are not a list here", std::nullopt;
        for (const json& u : a) {
            double loca = 0, n = 0;
            const json* l = u.is_object() ? member_ci(u, "locaId") : nullptr;
            const json* v = u.is_object() ? member_ci(u, "value") : nullptr;
            if (!l || !v || !number_of(l->is_object() && l->contains("value") ? (*l)["value"] : *l, &loca) || static_cast<uint32_t>(loca) != row.row_loca ||
                !number_of(*v, &n))
                continue;
            const uint8_t fmt = row.row_format;
            return Value::number(fmt == 1 || fmt == 4 ? n / 100.0 : fmt == 2 ? n / 1000.0 : n);
        }
        return why->clear(), Value{};
    }
    // eventTime: the first event of a kind ("<list>[<Type>#0].time"), read as a time; the live back-end moves every event of
    // that kind at the same time with it (regmap/README.md)
    if (c == "int" || c == "float" || c == "bool" || c == "time" || c == "eventTime") {
        if (!at(0, &a)) return std::nullopt;
        return scalar(f, f.type == FieldType::List ? f.element : f.type, a, why);
    }
    if (c == "position") {
        // a world position's axis: 32.32 fixed-point metres (keen::WorldPosition), exact as a double up to 2^53 / 2^32 m
        if (!at(0, &a)) return std::nullopt;
        double d = 0;
        if (!number_of(a, &d)) return *why = "not a number: " + a.dump(), std::nullopt;
        return Value::number(d / kPositionUnit);
    }
    if (c == "enum") {
        if (!at(0, &a)) return std::nullopt;
        if (auto k = kiln_enum(row, a)) return Value::text(*k);
        return *why = "the game's value " + a.dump() + " has no Kiln name", std::nullopt;
    }
    if (c == "optionalEnum") {
        if (!at(0, &a)) return std::nullopt;
        double on = 0;
        if (!number_of(a, &on)) return *why = "not a bool: " + a.dump(), std::nullopt;
        if (on == 0) return Value::text("none");
        if (!at(1, &b)) return std::nullopt;
        if (auto k = kiln_enum(row, b)) return Value::text(*k);
        return *why = "the game's value " + b.dump() + " has no Kiln name", std::nullopt;
    }
    if (c == "flags") {
        if (!at(0, &a)) return std::nullopt;
        std::set<std::string> on;
        for (const auto& x : a.is_array() ? a : json::array())
            if (auto k = kiln_enum(row, x)) on.insert(*k);
        std::vector<Value> out;
        for (const std::string& n : f.enum_values)
            if (on.count(n)) out.push_back(Value::text(n));
        return Value::of_list(std::move(out));
    }
    if (c == "flag") {  // one named bit of a bitmask: whether it is set (creatures.tameable)
        if (!at(0, &a)) return std::nullopt;
        bool on = false;
        for (const auto& x : a.is_array() ? a : json::array())
            if (kiln_enum(row, x)) on = true;  // the row maps exactly one game name
        return Value::boolean(on);
    }
    if (c == "ref" && row.num_range) {
        // EMBER Q1a: the one path is a number (an item's placed material cell); one in [lo, hi] names the entry whose 32-bit id is
        // the number minus lo (a 32-bit id of 0 included: building material 0 is cell 128), 0 and any other none. 0 is the
        // game's empty cell (docs/re/building.md 1.1), every item that places nothing: none quietly, never "names no entry"
        if (!at(0, &a)) return std::nullopt;
        double n = 0;
        if (!number_of(a, &n) || n == 0 || n < row.num_lo || n > row.num_hi) return Value{};
        if (refs)
            if (auto id = refs(f.ref, std::string(), static_cast<uint32_t>(n) - row.num_lo)) return Value::text(*id);
        return Value{};
    }
    if (c == "ref") {
        if (!at(0, &a)) return std::nullopt;
        if (row.paths.size() == 1 && a.is_number()) return ref_of(f.ref, a, json());  // one path, a 32-bit id (a spawn table's fish)
        if (row.paths.size() == 1) return ref_of(f.ref, json(), a);  // one path: the reference alone (a creature's arsenal)
        if (!get(row.paths[1], &b, why)) b = nullptr;
        return ref_of(f.ref, a, b);
    }
    if (c == "component") {  // the first of the row's component types the entry holds (creatures.kind)
        for (const std::string& p : row.paths) {
            std::string w;
            if (!get(p, &a, &w)) continue;
            for (const auto& [k, v] : row.values)
                if (v == p) return Value::text(k);
        }
        return *why = "the entry holds none of the row's components", std::nullopt;
    }
    if (c == "hasComponent") {  // whether the template holds the component (storage.craftingStock, water): never null
        if (row.paths.empty()) return *why = "the row has no path", std::nullopt;
        std::string w;
        return Value::boolean(get(row.paths[0], &a, &w));
    }
    if (c == "refList") {
        if (!at(0, &a)) return std::nullopt;
        if (row.paths.size() > 1 && !get(row.paths[1], &b, why)) b = json::array();
        std::vector<Value> out;
        const size_t n = std::max(a.is_array() ? a.size() : 0, b.is_array() ? b.size() : 0);
        for (size_t i = 0; i < n; ++i) {
            const json g = a.is_array() && i < a.size() ? a[i] : json();
            const json k = b.is_array() && i < b.size() ? b[i] : json();
            const Value v = ref_of(f.ref, k, g);
            if (v.kind == Value::Text) out.push_back(v);
        }
        return Value::of_list(std::move(out));
    }
    if (c == "formula") {
        std::vector<double> in;
        for (size_t i = 0; i < row.paths.size(); ++i) {
            double d = 0;
            if (!at(i, &a) || !number_of(a, &d)) return *why = why->empty() ? "a formula input is not a number" : *why, std::nullopt;
            in.push_back(d);
        }
        double v = 0;
        if (!formulas::read(row.formula, in, formulas::constants_of(balance), &v)) return *why = "the formula " + row.formula + " gives no value here", std::nullopt;
        return f.type == FieldType::Int ? Value::integer(static_cast<int64_t>(std::llround(v))) : Value::number(v);
    }
    if (c == "impactConfig" && row.config == kShownConfig) {  // perks.value: the entry's one whole or fractional configuration
        if (row.paths.empty()) return *why = "the row has no path", std::nullopt;
        if (!get(row.paths[0], &a, why)) return std::nullopt;
        const json* only = nullptr;
        size_t n = 0;
        for (auto it = a.begin(); a.is_object() && it != a.end(); ++it)
            if (const json* t = it.value().is_object() ? member_ci(it.value(), "$config") : nullptr; t && t->is_string() &&
                shown_config_type(t->get<std::string>().substr(t->get<std::string>().rfind(':') == std::string::npos ? 0 : t->get<std::string>().rfind(':') + 1)))
                ++n, only = &it.value();
        if (n == 0) return Value{};  // a perk without a value (the simple armour and damage perks): null
        if (n != 1 || !only->contains("value")) return *why = "the entry holds more than one value", std::nullopt;
        return scalar(f, f.type, (*only)["value"], why);
    }
    if (c == "impactConfig" && row.config == kProgramConfig) {
        // buffs.tick.interval: the config the entry's program reads it from; an entry whose program Kiln does not map, or that
        // does not carry that config (its program's own default applies then), has no value of it: null, never a note
        if (row.paths.size() != 2) return *why = "the row has no program path", std::nullopt;
        std::string w;
        if (!get(row.paths[1], &b, &w) || !b.is_string()) return Value{};
        const auto it = row.programs.find(lc(b.get<std::string>()));
        if (it == row.programs.end()) return Value{};
        if (!get(row.paths[0] + "." + it->second, &a, &w)) return Value{};
        if (a.is_object() && a.contains("value")) a = a["value"];
        if (a.is_null()) return Value{};  // the configurations do not hold it (the view gives null)
        return scalar(f, f.type, a, why);
    }
    if (c == "impactConfig") {
        if (row.paths.empty()) return *why = "the row has no path", std::nullopt;
        if (!get(row.paths[0] + "." + config_path(row.config), &a, why)) {
            // dev.32 J1c: an entry whose configurations are there but do not hold this config (an item that is no gem) has no
            // value of it: null, never a note per entry; configurations that do not read are a mapping this build broke
            std::string w;
            if (json configs; get(row.paths[0], &configs, &w) && configs.is_object()) return why->clear(), Value{};
            return std::nullopt;
        }
        if (a.is_object() && a.contains("value")) a = a["value"];
        if (a.is_null()) return Value{};  // the live view gives an absent config as null (dev.32 J1c: every kind, as enums)
        // spells-registry-builder (32.37): a reference config (items.debuff, a BuffType) names an entry of the field's ref registry
        if (f.type == FieldType::Id && !f.ref.empty()) return ref_of(f.ref, json(), a);
        if (f.type == FieldType::Enum) {  // dev.32 round 2 (impacts.pushBack): an enum config, its game name as Kiln's (the row's values)
            if (a.is_null()) return Value{};  // an impact whose configurations do not hold it: no value, never a note per entry
            if (auto k = kiln_enum(row, a)) return Value::text(*k);
            return *why = "the game's value " + a.dump() + " has no Kiln name", std::nullopt;
        }
        return scalar(f, f.type, a, why);
    }
    if (c == "configMap") {  // dev.32 R2d (buffs.configs): every config of the entry by its id, each with its own kind
        if (row.paths.empty()) return *why = "the row has no path", std::nullopt;
        if (!get(row.paths[0], &a, why)) return std::nullopt;
        if (!a.is_object()) return *why = "the configurations are not an object here", std::nullopt;
        std::vector<std::pair<std::string, Value>> cells;
        for (auto it = a.begin(); it != a.end(); ++it) {
            std::string key;
            if (map_key_text(it.key(), &key) && it.value().is_object()) cells.emplace_back(key, config_cell(it.value()));
        }
        std::sort(cells.begin(), cells.end(), [](const auto& x, const auto& y) { return x.first < y.first; });
        Value m;
        m.kind = Value::Struct;
        for (auto& [k, v] : cells) m.keys.push_back(k), m.list.push_back(std::move(v));
        return m;
    }
    if (c == "unlock") {
        // rel322: the live binder's own rule (live_conv.h unlock_value) over the requirement's bytes, so the model and the binder read
        // the same bytes the same way: cleared bytes hold enum names ("GreaterThan", "Extern") and are still no requirement. A source
        // without the bytes (a decoded tree) reads the requirement's numbers and references instead
        if (row.paths.empty()) return *why = "the row has no path", std::nullopt;
        if (json raw; get(row.paths[0] + kRawBytes, &raw, why) && raw.is_array() && !raw.empty() && raw.size() <= liveconv::kMaxBytes) {
            uint8_t bytes[liveconv::kMaxBytes] = {};
            for (size_t i = 0; i < raw.size(); ++i) bytes[i] = raw[i].is_number_unsigned() ? static_cast<uint8_t>(raw[i].get<uint64_t>()) : 0;
            return why->clear(), liveconv::unlock_value(bytes, raw.size());
        }
        why->clear();
        if (!at(0, &a)) return std::nullopt;
        bool set = false;
        if (a.is_object())
            for (auto it = a.begin(); it != a.end(); ++it) {
                double d = 0;
                if (number_of(it.value(), &d) && d != 0) set = true;
                if (it.value().is_string() && !is_none_ref(it.value())) set = true;
            }
        return Value::text(set ? "game" : "always");
    }
    // the elements of a list: a scalar each, or a struct of the element rows ("<list>[].<leaf>") over the element
    auto element_value = [&](const json& el, Value* out) {
        if (f.element != FieldType::Struct) {
            if (auto v = scalar(f, f.element, el, why)) return *out = *v, true;
            return false;
        }
        std::vector<std::pair<std::string, Value>> leaves;
        for (const FieldSpec& leaf : f.element_fields) {
            if (!side_available(leaf.side, side)) continue;
            const auto lr = reg.rows.find(f.name + "[]." + leaf.name);
            if (lr == reg.rows.end()) continue;
            MemberFn in = [&](const std::string& path, json* o, std::string* w) { return jwalk(el, path, false, o, w); };
            std::string w;
            auto v = decode(reg, lr->second, leaf, in, refs, balance, &w, side);
            leaves.emplace_back(leaf.name, v ? *v : Value{});
        }
        std::sort(leaves.begin(), leaves.end(), [](const auto& x, const auto& y) { return x.first < y.first; });
        Value s;
        s.kind = Value::Struct;
        for (auto& [k, v] : leaves) s.keys.push_back(k), s.list.push_back(std::move(v));
        return *out = std::move(s), true;
    };
    if (c == "list") {
        if (!at(0, &a)) return std::nullopt;
        if (!a.is_array()) return *why = "not a list: " + a.dump().substr(0, 80), std::nullopt;
        std::vector<Value> out;
        for (const auto& el : a) {
            Value v;
            if (!element_value(el, &v)) return std::nullopt;
            out.push_back(std::move(v));
        }
        return Value::of_list(std::move(out));
    }
    if (c == "stackCount") {
        // the element is an item stack or an input category: the count of the one that is set
        if (row.paths.size() < 2) return *why = "the row needs two paths", std::nullopt;
        const std::string parent = row.paths[0].substr(0, row.paths[0].rfind('.'));
        json id, ref;
        std::string w;
        const bool item = (get(parent + ".item", &id, &w) && id.is_number() && id.get<double>() != 0) ||
                          (get(parent + ".itemRef", &ref, &w) && !is_none_ref(ref));
        if (!get(row.paths[item ? 0 : 1], &a, why)) return std::nullopt;
        return scalar(f, FieldType::Int, a, why);
    }
    if (c == "inventoryWalk") {
        if (!at(0, &a)) return std::nullopt;
        std::vector<Value> out;
        std::function<bool(const json&, int)> walk = [&](const json& g, int depth) {
            if (depth > 8 || !g.is_object()) return true;
            if (const json* st = member_ci(g, "stacks"); st && st->is_array())
                for (const auto& s : *st) {
                    if (out.size() >= kMaxWalk) return false;
                    Value v;
                    if (!element_value(s, &v)) return false;
                    out.push_back(std::move(v));
                }
            if (const json* gs = member_ci(g, "groups"); gs && gs->is_array())
                for (const auto& x : *gs)
                    if (!walk(x, depth + 1)) return false;
            return true;
        };
        if (!walk(a, 0)) return *why = why->empty() ? "the table has more than 4096 stacks" : *why, std::nullopt;
        return Value::of_list(std::move(out));
    }
    return *why = "conversion " + c + " is not decoded", std::nullopt;
}

bool encode_leaf(const FieldSpec& spec, const map::Row& r, const Value& x, json* out, std::string* why) {
    if (r.conv == "enum") {
        if (x.kind == Value::Text) {
            if (const auto it = r.values.find(x.t); it != r.values.end()) return *out = it->second, true;
            if (r.values.empty() && is_raw_field(r.field)) return *out = x.t, true;
        }
        return *why = "no game value for " + x.text_of(), false;
    }
    if (r.conv == "position") {
        if (!x.numeric() || !std::isfinite(x.as_double())) return *why = "not a number: " + x.text_of(), false;
        const double fixed = std::round(x.as_double() * kPositionUnit);
        if (!(fixed >= -0x1p63 && fixed < 0x1p63)) return *why = x.text_of() + " m does not fit the game's storage of this field", false;
        return *out = static_cast<int64_t>(fixed), true;
    }
    if (r.conv == "ref" && x.kind == Value::Int) return *out = x.i, true;  // an item by its number (a spawn table's fish)
    if (r.conv != "int" && r.conv != "float" && r.conv != "bool" && r.conv != "time")
        return *why = "the boot back-end does not write " + r.conv + " values", false;
    if (x.kind == Value::Bool) return *out = x.b, true;
    if (!x.numeric()) return *why = "not a number: " + x.text_of(), false;
    *out = spec.type == FieldType::Int || (spec.type == FieldType::List && spec.element == FieldType::Int) ? json(x.i) : json(x.as_double());
    if (x.kind == Value::Num && spec.type == FieldType::Int) *out = static_cast<int64_t>(std::llround(x.d));
    return true;
}

bool encode(const map::RegistryMap& reg, const map::Row& row, const FieldSpec& f, const Value& v, const Value& below,
            std::vector<std::pair<std::string, json>>* writes, std::string* why, const std::string& side) {
    auto scalar_json = [&](const FieldSpec& spec, const map::Row& r, const Value& x, json* out) { return encode_leaf(spec, r, x, out, why); };
    if (row.paths.empty()) return *why = "the row has no path", false;
    if (row.conv != "list") {
        if (v == below) return true;
        json j;
        if (!scalar_json(f, row, v, &j)) return false;
        writes->emplace_back(row.paths[0], std::move(j));
        return true;
    }
    if (v.kind != Value::List || below.kind != Value::List) return *why = "not a list", false;
    if (v.list.size() != below.list.size())
        return *why = "the boot back-end writes " + f.name + "'s elements in place: its length (" + std::to_string(below.list.size()) + ") cannot change", false;
    for (size_t i = 0; i < v.list.size(); ++i) {
        if (v.list[i] == below.list[i]) continue;
        const std::string at = row.paths[0] + "[" + std::to_string(i) + "]";
        if (f.element != FieldType::Struct) {
            map::Row er = row;
            er.conv = f.element == FieldType::Float ? "float" : f.element == FieldType::Bool ? "bool" : "int";
            json j;
            if (!scalar_json(element_spec(f), er, v.list[i], &j)) return false;
            writes->emplace_back(at, std::move(j));
            continue;
        }
        const Value& now = v.list[i];
        const Value& was = below.list[i];
        for (size_t k = 0; k < now.keys.size(); ++k) {
            const Value* old = was.leaf(now.keys[k]);
            if (old && *old == now.list[k]) continue;
            const auto lr = reg.rows.find(f.name + "[]." + now.keys[k]);
            const FieldSpec* leaf = f.element_field(now.keys[k]);
            if (leaf && !side_available(leaf->side, side)) continue;
            if (lr == reg.rows.end() || !leaf || lr->second.paths.empty()) return *why = f.name + "[]." + now.keys[k] + " has no row", false;
            json j;
            if (!scalar_json(*leaf, lr->second, now.list[k], &j)) return false;
            writes->emplace_back(at + "." + lr->second.paths[0], std::move(j));
        }
    }
    return true;
}

// ---- the hooks registries' values ----
namespace {
std::mutex g_hooks_mu;
HookValueFn g_hooks;
}  // namespace
void set_hook_values(HookValueFn fn) {
    std::lock_guard lk(g_hooks_mu);
    g_hooks = std::move(fn);
}

// ---- the model ----
struct Model::Impl {
    const map::RegMap& rm;
    const Schema& schema;
    struct FieldCache {
        bool decoded_marked = false;
        std::vector<uint8_t> state;  // 0 = unread, 1 = value, 2 = failed
        std::vector<std::optional<Value>> vals;
        std::unordered_map<size_t, std::string> failed;
    };
    struct Reg {
        bool built = false, failed = false, unavailable = false;
        std::string why;
        const map::EntrySource* src = nullptr;
        const map::RegistryMap* map = nullptr;
        std::vector<Entry> entries;
        std::unordered_map<std::string, size_t>* by_id = nullptr;  // the registry's ids in raws->ids (entries() sets it first)
        std::map<std::string, size_t> by_guid;
        std::map<uint32_t, size_t> by_num;
        std::unordered_map<std::string, FieldCache> field_cache;
    };
    std::map<std::string, Reg> regs;
    bool reward_names_ready = false;
    knowledge_rewards::Names reward_names;
    std::string reward_names_error;
    // dev.32 R3c (a nodeLinks row, skills.links): per "<registry>.<field>", each entry's linked entries (index order), built once
    std::map<std::string, std::vector<std::vector<size_t>>> links;
    std::map<std::tuple<std::string, size_t, std::string>, std::optional<Value>> values;
    std::map<std::tuple<std::string, size_t, std::string>, std::string> failed;
    std::vector<std::string> notes;
    std::set<std::string> noted;
    std::set<std::string> decoded;
    std::optional<std::map<std::string, double>> constants;
    std::map<std::string, std::vector<std::pair<KilnAssetKey, std::string>>> name_from_refs;
    std::vector<std::string> details;  // take_details()
    // The Advanced tier's raw members as read (raw()), and the ids that find them (every registry read: its entries' ids, one
    // key per registry in regs). Owned apart from the model: fill's BaseModel::raw shares it, and that base outlives the model
    // (stage-raw-uaf: the stage hands its base to the live back-end, whose recomposes resolve the stage's raw edits again after
    // run()'s model is gone). Only the model writes it, while it lives; read-only after.
    struct Raws {
        std::map<std::string, std::unordered_map<std::string, size_t>> ids;
        std::map<std::tuple<std::string, size_t, std::string>, std::optional<RawMember>> members;
        std::map<std::tuple<std::string, size_t, std::string>, std::string> failed;
    };
    std::shared_ptr<Raws> raws = std::make_shared<Raws>();
    void note(const std::string& n) {
        if (noted.insert(n).second) notes.push_back(n);
    }
};

Model::Model(Source& src, const map::RegMap& rm, const Schema& schema) : d_(std::make_unique<Impl>(Impl{rm, schema, {}, {}, {}, {}, {}, {}, {}, {}, {}})), src_(src) {}
Model::~Model() = default;

const std::vector<Entry>* Model::entries(const std::string& registry, std::string* why) {
    auto& R = d_->regs[registry];
    if (!R.by_id) R.by_id = &d_->raws->ids[registry];
    if (R.built) {
        if (R.failed || R.unavailable) *why = R.why;
        return R.failed ? nullptr : &R.entries;
    }
    R.built = true;
    if (const auto it = d_->rm.registries.find(registry); it != d_->rm.registries.end()) R.map = &it->second, R.src = &it->second.entries;
    else R.src = builtin(registry);
    auto fail = [&](const std::string& w) {
        R.failed = true;
        R.why = registry + ": " + w;
        *why = R.why;
        return nullptr;
    };
    if (!R.src) return fail("Kiln has no entry source for it on this build");
    const map::EntrySource& s = *R.src;
    const bool any_source = s.kind != map::EntryKind::Arrays || std::any_of(s.sources.begin(), s.sources.end(),
        [&](const map::EntrySource& one) { return side_available(one.side, d_->rm.side); });
    if (!side_available(s.side, d_->rm.side) || !any_source) {
        R.unavailable = true;
        R.why = d_->rm.side == "server" ? "client-only: not on this side" : "server-only: not on this side";
        *why = R.why;
        return &R.entries;
    }
    std::vector<KilnAssetKey> keys;
    std::string w;
    if (s.kind == map::EntryKind::LoreNotes) {
        std::vector<LoreNote> found;
        std::vector<Place> places;
        std::vector<std::string> notes;
        if (!lore_notes(src_, d_->rm.build.aliases, &found, &places, &notes, &w)) return fail(w);
        for (const std::string& n : notes) d_->note(n);
        for (size_t i = 0; i < found.size(); ++i) {
            Entry e;
            e.id = found[i].id, e.name = found[i].id.substr(found[i].id.find(':') + 1), e.guid = found[i].guid, e.num = found[i].num;
            e.place = places[i];
            R.by_id->emplace(e.id, i);
            R.by_num.emplace(e.num, i);
            if (!e.guid.empty()) R.by_guid.emplace(e.guid, i);
            R.entries.push_back(std::move(e));
        }
        return &R.entries;
    }
    if (s.kind == map::EntryKind::Arrays) {
        // every element of each source's array member, in every resource of the source's type: named by the source's pattern
        // over its 32-bit id member, or over the smallest usedBy id of the elements that use it (a world table: the scene
        // node of its first chest; element_num gives its number); no GUID of its own, never named by its index
        std::vector<map::GameEntry> game;
        for (const map::EntrySource& one : s.sources) {
            if (!side_available(one.side, d_->rm.side)) continue;
            keys.clear();
            if (!src_.list(one.resource_type, &keys, &w)) return fail(w);
            for (const KilnAssetKey& k : keys) {
                size_t n = 0;
                if (!src_.count(Place{k, one.resource_type, one.array, -1}, &n, &w)) return fail(w);
                const std::string gtext = lc(guid_text(k.guid));
                std::vector<uint32_t> key(n, 0);
                std::vector<bool> used(n, false);
                if (one.id.empty() && n) {
                    // the users: each points at an element by index; the element's key is the smallest user id
                    size_t users = 0;
                    if (!src_.count(Place{k, one.resource_type, one.used_by_array, -1}, &users, &w)) return fail(w);
                    for (size_t u = 0; u < users; ++u) {
                        json ji, jk;
                        std::string e1;
                        double at = 0, uid = 0;
                        const Place up{k, one.resource_type, one.used_by_array, static_cast<int32_t>(u)};
                        if (!src_.member(up, one.used_by_index, &ji, &e1) || !id_of(ji, &at) || !src_.member(up, one.used_by_id, &jk, &e1) ||
                            !id_of(jk, &uid))
                            return fail(one.resource_type + " " + one.used_by_array + " element " + std::to_string(u) + " has no index or 32-bit id: " + e1);
                        if (at < 0 || at >= static_cast<double>(n)) continue;  // points at no element of this resource
                        const size_t i = static_cast<size_t>(at);
                        const uint32_t v = static_cast<uint32_t>(uid);
                        if (!used[i] || v < key[i]) key[i] = v, used[i] = true;
                    }
                    size_t unused = 0;
                    for (size_t i = 0; i < n; ++i) unused += used[i] ? 0 : 1;
                    if (unused)
                        d_->note(registry + ": " + std::to_string(unused) + " of " + std::to_string(n) + " elements of " + one.resource_type + " " + gtext.substr(0, 8) +
                                 " are used by nothing that names them; they are not entries");
                }
                for (size_t i = 0; i < n; ++i) {
                    Entry e;
                    e.place = Place{k, one.resource_type, one.array, static_cast<int32_t>(i)};
                    if (!one.id.empty()) {
                        json j;
                        std::string e1;
                        double num = 0;
                        if (!src_.member(e.place, one.id, &j, &e1) || !id_of(j, &num)) return fail(one.resource_type + " element " + std::to_string(i) + " has no 32-bit id: " + e1);
                        e.num = static_cast<uint32_t>(num);
                        e.name = map::element_name(one, e.num, gtext);
                    } else {
                        if (!used[i]) continue;
                        e.num = map::element_num(k.guid, key[i]);
                        e.name = map::element_name(one, key[i], gtext);
                    }
                    game.push_back({"", e.name, e.num, {}});
                    R.entries.push_back(std::move(e));
                }
            }
        }
        std::vector<std::string> notes;
        const std::vector<std::string> ids = map::assign_ids(registry, s, d_->rm.build.aliases, game, nullptr, &notes);
        for (const std::string& n : notes) d_->note(n);
        for (size_t i = 0; i < R.entries.size() && i < ids.size(); ++i) {
            const std::string id = lc(ids[i]);
            R.entries[i].id = id;
            R.by_id->emplace(id, i);
            if (!R.by_num.emplace(R.entries[i].num, i).second) d_->note(registry + ": " + id + " has the 32-bit number of an earlier entry; live edits reach the first");
        }
        return &R.entries;
    }
    if (s.kind == map::EntryKind::Resources) {
        // whole resources of several types, source by source. An entry is named by the entry of an earlier source that refers
        // to it (namedBy: a spawn table by its fishing spot), else by its own name member, else by its source's pattern
        std::vector<map::GameEntry> game;
        for (const map::EntrySource& one : s.sources) {
            std::map<std::string, std::string> referred;  // a resource's GUID -> the smallest name of the entries naming it
            if (!one.named_by.empty())
                for (size_t i = 0; i < R.entries.size(); ++i) {
                    json ref;
                    std::string e1;
                    if (!src_.member(R.entries[i].place, one.named_by, &ref, &e1) || is_none_ref(ref) || game[i].name.empty()) continue;
                    const auto [it, added] = referred.emplace(lc(ref.get<std::string>()), game[i].name);
                    if (!added && game[i].name < it->second) it->second = game[i].name;
                }
            keys.clear();
            if (!src_.list(one.resource_type, &keys, &w)) return fail(w);
            for (const KilnAssetKey& k : keys) {
                const Place p{k, one.resource_type, "", -1};
                bool holds = one.with_component.empty();
                for (size_t c = 0; !holds && c < one.with_component.size(); ++c) {
                    std::string e1;
                    holds = src_.has_member(p, one.with_component[c], &e1);
                }
                if (!holds) continue;
                Entry e;
                e.place = p;
                e.guid = lc(guid_text(k.guid));
                e.num = fnv1a(k.guid, 16);
                std::string name;
                json j;
                std::string e1;
                if (const auto it = referred.find(e.guid); it != referred.end()) name = it->second;
                else if (!one.name.empty() && src_.member(p, one.name, &j, &e1) && j.is_string()) name = j.get<std::string>();
                if (!name.empty()) name = one.name_prefix + name;
                else {
                    std::string hex;
                    for (char c : e.guid)
                        if (c != '-') hex += c;
                    char buf[64] = {};
                    std::snprintf(buf, sizeof buf, one.unnamed.c_str(), hex.c_str());
                    name = buf;
                }
                e.name = name;
                game.push_back({e.guid, e.name, e.num, {}, 0});
                R.entries.push_back(std::move(e));
            }
        }
        std::vector<std::string> notes;
        const std::vector<std::string> ids = map::assign_ids(registry, s, d_->rm.build.aliases, game, nullptr, &notes);
        for (const std::string& n : notes) d_->note(n);
        for (size_t i = 0; i < R.entries.size() && i < ids.size(); ++i) {
            const std::string id = lc(ids[i]);
            R.entries[i].id = id;
            R.by_id->emplace(id, i);
            R.by_guid.emplace(R.entries[i].guid, i);
            R.by_num.emplace(R.entries[i].num, i);
        }
        return &R.entries;
    }
    if (s.kind != map::EntryKind::Hooks && !src_.list(s.resource_type, &keys, &w)) return fail(w);
    std::vector<Place> places;
    if (s.kind == map::EntryKind::Hooks) {
        places.push_back({KilnAssetKey{}, kHooksType, "", -1});  // one entry, no resource: its values are Kiln's hooks
    } else if (s.kind == map::EntryKind::Resource) {
        for (const KilnAssetKey& k : keys) {
            const Place p{k, s.resource_type, "", -1};
            // creatures: only the templates that hold one of the source's components (an enemy's, an animal's behaviour)
            bool holds = s.with_component.empty();
            for (size_t c = 0; !holds && c < s.with_component.size(); ++c) {
                std::string w;
                holds = src_.has_member(p, s.with_component[c], &w);
            }
            if (holds) places.push_back(p);
        }
    } else if (s.kind == map::EntryKind::Single) {
        for (const KilnAssetKey& k : keys)
            if (lc(guid_text(k.guid)) == lc(s.resource_guid)) places.push_back({k, s.resource_type, "", -1});
        if (places.empty()) return fail("the game data has no " + s.resource_type + " " + s.resource_guid);
    } else {
        if (keys.empty()) return fail("the game data has no " + s.resource_type);
        if (keys.size() > 1) d_->note(registry + ": " + std::to_string(keys.size()) + " resources of " + s.resource_type + "; the first is read");
        size_t n = 0;
        const Place whole{keys[0], s.resource_type, s.array, -1};
        if (!src_.count(whole, &n, &w)) return fail(w);
        for (size_t i = 0; i < n; ++i) places.push_back({keys[0], s.resource_type, s.array, static_cast<int32_t>(i)});
    }
    // drop tables: the templates that use them name them
    std::map<std::string, std::vector<std::string>> users;
    if (!s.name_from.empty()) {
        std::string tw;
        const std::vector<Entry>* templates = entries("templates", &tw);
        if (!templates) d_->note(registry + ": drop tables are named by their GUIDs (" + tw + ")");
        const size_t dot = s.name_from.find('.');
        std::string comp = dot == std::string::npos ? s.name_from : s.name_from.substr(0, dot);
        if (const size_t ns = comp.rfind("::"); ns != std::string::npos) comp = comp.substr(ns + 2);
        const std::string path = comp + (dot == std::string::npos ? "" : s.name_from.substr(dot));
        auto& nf_out = d_->name_from_refs[s.name_from];
        nf_out.clear();
        for (const Entry& t : templates ? *templates : std::vector<Entry>()) {
            json ref;
            std::string e;
            if (!src_.member(t.place, path, &ref, &e) || is_none_ref(ref)) continue;
            const std::string target = lc(ref.get<std::string>());
            users[target].push_back(t.id.substr(t.id.find(':') + 1));
            nf_out.emplace_back(t.place.key, target);
        }
    }
    std::map<uint32_t, std::string> by_item;
    std::map<std::string, std::string> by_key_guid;
    if (!s.key.empty()) {  // loot: its item's id (by 32-bit id); creatures: its template's id (by GUID)
        std::string iw;
        const std::vector<Entry>* keyed = entries(s.key, &iw);
        if (!keyed) return fail("its entries are named by " + s.key + ": " + iw);
        for (const Entry& e : *keyed) {
            by_item.emplace(e.num, e.id);
            if (!e.guid.empty()) by_key_guid.emplace(e.guid, e.id);
        }
    }
    std::vector<map::GameEntry> game;
    for (const Place& p : places) {
        Entry e;
        e.place = p;
        json j;
        std::string e1;
        if (!s.name.empty() && src_.member(p, s.name, &j, &e1) && j.is_string()) e.name = j.get<std::string>();
        if (s.kind == map::EntryKind::Hooks) {
            e.guid = lc(added_guid(registry, "game:" + s.unnamed));  // the id table's key: fixed, as an added entry's
        } else if (!s.guid.empty()) {
            if (src_.member(p, s.guid, &j, &e1) && !is_none_ref(j)) e.guid = lc(j.get<std::string>());
        } else if (p.array.empty()) {
            e.guid = lc(guid_text(p.key.guid));
        }
        double n = 0;
        if (!s.id.empty() && src_.member(p, s.id, &j, &e1) && number_of(j, &n)) e.num = static_cast<uint32_t>(n);
        else if (s.id.empty() && p.array.empty()) e.num = fnv1a(p.key.guid, 16);
        if (!s.name_from.empty()) e.named_by = users[e.guid];
        uint32_t key = 0;  // stations: the item that builds the entry names it (keyMember)
        if (!s.key_member.empty() && src_.member(p, s.key_member, &j, &e1) && number_of(j, &n)) key = static_cast<uint32_t>(n);
        e.key_member = key;
        game.push_back({e.guid, e.name, e.num, e.named_by, key});
        R.entries.push_back(std::move(e));
    }
    std::vector<std::string> notes;
    const std::vector<std::string> ids = map::assign_ids(registry, s, d_->rm.build.aliases, game, s.key == "items" ? &by_item : nullptr, &notes,
                                                         s.key.empty() || s.key == "items" ? nullptr : &by_key_guid);
    for (const std::string& n : notes) d_->note(n);
    for (size_t i = 0; i < R.entries.size() && i < ids.size(); ++i) {
        // every Kiln id is lower case (the id grammar; kiln.registry's select walks ids as stored): a pinned id that is not is
        // folded and named
        std::string id = ids[i];
        if (lc(id) != id || !map::is_kiln_id(lc(id))) {
            d_->note(registry + ": the id " + id + " is not a lower-case Kiln id: " + lc(id) + " is used");
            id = lc(id);
        }
        R.entries[i].id = id;
        R.by_id->emplace(id, i);
        if (!R.entries[i].guid.empty()) R.by_guid.emplace(R.entries[i].guid, i);
        // an array's elements by their id member: 0 is an id there too (building material 0, EMBER Q1a's placedMaterial)
        if (R.entries[i].num || (s.kind == map::EntryKind::Array && !s.id.empty())) R.by_num.emplace(R.entries[i].num, i);
    }
    return &R.entries;
}

const Entry* Model::find(const std::string& registry, const std::string& kiln_id) {
    std::string why;
    if (!entries(registry, &why)) return nullptr;
    const auto& R = d_->regs[registry];
    const auto it = R.by_id->find(lc(kiln_id));
    return it == R.by_id->end() ? nullptr : &R.entries[it->second];
}

const std::map<std::string, double>& Model::balance_constants_ref() {
    if (d_->constants) return *d_->constants;
    d_->constants.emplace();
    std::string why;
    const std::vector<Entry>* b = entries("balance", &why);
    if (b && !b->empty())
        for (const char* k : {"gear.seed", "gear.creep", "gear.armorOffset", "gear.armorGradient"})
            if (auto v = value("balance", 0, k, &why); v && v->numeric()) (*d_->constants)[k] = v->as_double();
    return *d_->constants;
}

std::map<std::string, double> Model::balance_constants() { return balance_constants_ref(); }

std::optional<Value> Model::value(const std::string& registry, size_t i, const std::string& field, std::string* why) {
    const RegistrySpec* rs = d_->schema.registry(registry);
    const FieldSpec* f = rs ? rs->field(field) : nullptr;
    if (f && !side_available(f->side, d_->rm.side)) {
        *why = f->side + "-only: not on this side";
        return std::nullopt;  // not decoded, not a failed read, and no value cached on the opposite side
    }
    auto& R = d_->regs[registry];
    if (R.built && !R.failed && i < R.entries.size()) {
        if (const auto fc = R.field_cache.find(field); fc != R.field_cache.end() && i < fc->second.state.size() && fc->second.state[i] != 0) {
            if (fc->second.state[i] == 2) *why = fc->second.failed[i];
            return fc->second.vals[i];
        }
    } else if (R.built) {
        const auto key = std::make_tuple(registry, i, field);
        if (const auto it = d_->values.find(key); it != d_->values.end()) {
            if (!it->second) *why = d_->failed[key];
            return it->second;
        }
    }
    const std::vector<Entry>* es = entries(registry, why);
    auto done = [&](std::optional<Value> v, const std::string& w) {
        if (es && i < es->size()) {
            auto& fc = R.field_cache[field];
            if (!fc.decoded_marked) {
                fc.decoded_marked = true;
                d_->decoded.insert(registry + "." + field);
            }
            if (fc.state.size() < es->size()) {
                fc.state.resize(es->size(), 0);
                fc.vals.resize(es->size());
            }
            if (!v) fc.failed[i] = w, *why = w;
            fc.state[i] = v ? 1 : 2;
            fc.vals[i] = std::move(v);
            return fc.vals[i];
        }
        const auto key = std::make_tuple(registry, i, field);
        if (!v) d_->failed[key] = w, *why = w;
        d_->decoded.insert(registry + "." + field);
        return d_->values.emplace(key, std::move(v)).first->second;
    };
    if (!es || i >= es->size()) return done(std::nullopt, es ? "no such entry" : *why);
    if (!f || !R.map) return done(std::nullopt, registry + "." + field + " is not in the schema");
    const auto row = R.map->rows.find(field);
    if (row == R.map->rows.end()) return done(std::nullopt, registry + "." + field + " has no regmap row");
    const Place place = (*es)[i].place;
    if (row->second.conv == "knowledgeKind") {
        if (!d_->reward_names_ready) {
            d_->reward_names_ready = true;
            constexpr const char* query_type = "keen::GameKnowledgeQueryResourceDb";
            std::vector<KilnAssetKey> keys;
            std::string error;
            if (!src_.list(query_type, &keys, &error) || keys.empty()) d_->reward_names_error = "the game's named knowledge queries are not available";
            for (const auto& key : keys) {
                size_t count = 0;
                if (!src_.count({key, query_type, "queries", -1}, &count, &error)) { d_->reward_names_error = error; break; }
                for (size_t q = 0; q < count; ++q) {
                    json actions;
                    if (!src_.member({key, query_type, "queries", static_cast<int32_t>(q)}, "actions", &actions, &error) || !actions.is_array()) {
                        d_->reward_names_error = "the game's named knowledge actions did not read"; break;
                    }
                    for (const auto& action : actions) {
                        const auto type = action.find("type");
                        if (type == action.end() || !type->is_string()) {
                            d_->reward_names_error = "a knowledge query action has no readable type";
                            break;
                        }
                        if (*type != "Knowledge") continue;
                        const auto name = action.find("name"), query = action.find("query");
                        double id = 0;
                        if (name == action.end() || !name->is_string() || query == action.end() || !query->contains("knowledgeOrQueryId") ||
                            !id_of((*query)["knowledgeOrQueryId"], &id) || id < 0 || id > UINT32_MAX) {
                            d_->reward_names_error = "a named knowledge action has no readable name or flag id";
                            break;
                        }
                        knowledge_rewards::add_name(d_->reward_names, static_cast<uint32_t>(id), name->get<std::string>());
                    }
                    if (!d_->reward_names_error.empty()) break;
                }
                if (!d_->reward_names_error.empty()) break;
            }
            if (d_->reward_names_error.empty() && d_->reward_names.empty())
                d_->reward_names_error = "the knowledge queries hold no readable flag names";
        }
        if (!d_->reward_names_error.empty()) return done(std::nullopt, d_->reward_names_error);
        return done(Value::text(knowledge_rewards::kind(d_->reward_names, (*es)[i].num)), "");
    }
    if (row->second.conv == "knowledgeRewards") {
        std::string error;
        const auto* rewards = entries("knowledge", &error);
        if (!rewards) return done(std::nullopt, error);
        for (size_t n = 0; n < rewards->size(); ++n) {
            const auto kind = value("knowledge", n, "kind", &error);
            if (!kind) return done(std::nullopt, error);
            if (kind->kind == Value::Text && kind->t == row->second.config) {
                const auto amount = value("knowledge", n, "skillPoints", &error);
                return done(amount, error);
            }
        }
        return done(std::nullopt, "no " + row->second.config + " rewards could be classified from the game data");
    }

    // dev.32 R3c, skills.links: the entries that share a link id with this one, one in its first list (the links into it) and
    // the other in its second (the links out of it), either way: every link is in its source's outgoing and its target's
    // incoming list, so the nodes linked with a node are found from the nodes' own lists (docs/re/abilities.md)
    if (row->second.conv == "nodeLinks") {
        if (row->second.paths.size() != 2) return done(std::nullopt, registry + "." + field + ": a nodeLinks row names the two lists");
        auto& L = d_->links[registry + "." + field];
        if (L.empty()) {
            std::vector<std::vector<uint64_t>> in(es->size()), out(es->size());
            for (size_t k = 0; k < es->size(); ++k)
                for (int which = 0; which < 2; ++which) {
                    json a;
                    std::string w;
                    if (!src_.member((*es)[k].place, row->second.paths[which], &a, &w) || !a.is_array()) continue;
                    for (const json& x : a) {  // a link id: a one-value struct, read as its value (P1) or as {"value": n}
                        double n = 0;
                        if (number_of(x.is_object() && x.contains("value") ? x["value"] : x, &n)) (which ? out : in)[k].push_back(static_cast<uint64_t>(n));
                    }
                }
            std::map<uint64_t, std::vector<size_t>> sources, targets;  // link id -> the entries listing it out of / into them
            for (size_t k = 0; k < es->size(); ++k) {
                for (uint64_t id : out[k]) sources[id].push_back(k);
                for (uint64_t id : in[k]) targets[id].push_back(k);
            }
            L.resize(es->size());
            for (size_t k = 0; k < es->size(); ++k) {
                std::set<size_t> nb;
                for (uint64_t id : in[k])
                    for (size_t o : sources[id]) if (o != k) nb.insert(o);
                for (uint64_t id : out[k])
                    for (size_t o : targets[id]) if (o != k) nb.insert(o);
                L[k].assign(nb.begin(), nb.end());
            }
        }
        std::vector<Value> ids;
        for (size_t o : L[i]) ids.push_back(Value::text((*es)[o].id));
        return done(Value::of_list(std::move(ids)), "");
    }
    const bool is_hooks = R.src && R.src->kind == map::EntryKind::Hooks;
    MemberFn get = [&](const std::string& path, json* out, std::string* w) { return src_.member(place, path, out, w); };
    if (is_hooks)
        get = [](const std::string& path, json* out, std::string* w) {
            std::lock_guard lk(g_hooks_mu);
            if (!g_hooks) return *w = "Kiln's hooks of the game's code are not here", false;
            return g_hooks(path, out, w);
        };
    // dev.32 R3c: a skill node without the named config (a root has no amount) or whose config has no such member (a simple
    // config does not grow) has no value of it: null, as a creature without the component below (the live back-end refuses an
    // edit of it for that node alone). TM2: only a row that names its config; "program" (buffs.tick.interval) finds the config
    // by the entry's program in its own read below (as this check, it read "<configs>.program": every buff null)
    if (R.src && R.src->kind == map::EntryKind::Array && row->second.conv == "impactConfig" && !row->second.config.empty() &&
        row->second.config != kShownConfig && row->second.config != kProgramConfig && !row->second.paths.empty()) {
        std::string w;
        if (!src_.has_member(place, row->second.paths[0] + "." + config_path(row->second.config), &w)) return done(Value{}, "");
    }
    // kind resources: a row of one source type has no value on an entry of another, and a Kiln value that needs a component
    // none on a template without it (a spot's catch count): null
    if (R.src && R.src->kind == map::EntryKind::Resources) {
        if (!row->second.resource_type.empty() && row->second.resource_type != place.type) return done(Value{}, "");
        std::string w;
        if (map::is_kiln_valued(row->second.conv) &&
            std::any_of(row->second.needs.begin(), row->second.needs.end(), [&](const std::string& c) { return !src_.has_member(place, c, &w); }))
            return done(Value{}, "");
    }
    // A creature without the component a field lives in has no value of it: null, never an error or a note (most creatures
    // have no size of their own, only enemies have an arsenal); a live edit of it is refused for that entry.
    if (R.src && (R.src->resource_type == "keen::ecs::TemplateResource" ||
                  (R.src->kind == map::EntryKind::Resources && place.type == "keen::ecs::TemplateResource")) &&
        row->second.conv != "component" && row->second.conv != "hasComponent" && !row->second.paths.empty()) {
        const std::string& p0 = row->second.paths[0];
        std::string w;
        if (!src_.has_member(place, p0.substr(0, p0.find_first_of(".[")), &w)) return done(Value{}, "");
        // dev.32 J1c (impacts.radius): a list that holds no element of the variant the path selects (an impact shaped as a box
        // has no sphere) has none of the value either; a list that is not there stays an error
        if (const size_t sel = p0.rfind('#'); sel != std::string::npos)
            if (const size_t open = p0.rfind('[', sel); open != std::string::npos && open > 0) {
                size_t len = 0;
                if (!src_.has_member(place, p0, &w) && src_.list_size(place, p0.substr(0, open), &len, &w))
                    return done(Value{}, "");
            }
    }
    // spells-registry-builder (32.37, items.ability): a row into one element of a list ("sequences[0].sequence") of an entry whose
    // list is shorter (an item that plays no sequence) has none of the value: null, never a note per entry; a list that is not
    // there stays an error. Checking list_size directly avoids both decoding p0 twice and decoding the entire list to JSON.
    if (R.src && !row->second.paths.empty()) {
        const std::string& p0 = row->second.paths[0];
        const size_t open = p0.find('['), close = open == std::string::npos ? open : p0.find(']', open);
        if (open != std::string::npos && open > 0 && close != std::string::npos && close > open + 1 &&
            std::all_of(p0.begin() + static_cast<std::ptrdiff_t>(open) + 1, p0.begin() + static_cast<std::ptrdiff_t>(close),
                        [](char ch) { return std::isdigit(static_cast<unsigned char>(ch)) != 0; })) {
            unsigned long idx = 0;
            const char* num_begin = p0.data() + open + 1;
            const char* num_end = p0.data() + close;
            const auto parsed = std::from_chars(num_begin, num_end, idx);
            if (parsed.ec == std::errc() && parsed.ptr == num_end) {
                std::string w;
                size_t len = 0;
                if (!is_hooks) {
                    if (src_.list_size(place, p0.substr(0, open), &len, &w) && len <= idx) return done(Value{}, "");
                } else {
                    json j;
                    if (!get(p0, &j, &w) && get(p0.substr(0, open), &j, &w) && j.is_array() && j.size() <= idx) return done(Value{}, "");
                }
            }
        }
    }
    RefFn refs = [this](const std::string& reg, const std::string& guid, uint32_t num) -> std::optional<std::string> {
        std::string w;
        if (!entries(reg, &w)) return std::nullopt;
        const auto& T = d_->regs[reg];
        if (!guid.empty())
            if (const auto it = T.by_guid.find(guid); it != T.by_guid.end()) return T.entries[it->second].id;
        // attr-gear R4: a registry whose entries have no GUID, only a 32-bit id (skill nodes: the game's tree holds none), names an
        // entry by a reference as the game does, by the FNV-1a of its 16 bytes (releases[].skill; docs/re/abilities.md section 15)
        if (uint8_t bytes[16]; !guid.empty() && !num && T.by_guid.empty() && guid_parse(guid, bytes)) num = fnv1a(bytes, 16);
        if (num || guid.empty())  // a number alone may be 0 (a numRange row's: building material 0)
            if (const auto it = T.by_num.find(num); it != T.by_num.end()) return T.entries[it->second].id;
        d_->note(reg + ": a reference names no entry (" + (guid.empty() ? std::to_string(num) : guid) + "): read as none");
        return std::nullopt;
    };
    static const std::map<std::string, double> kNoConstants;
    const std::map<std::string, double>& constants = registry == "balance" && field.rfind("gear.", 0) == 0 ? kNoConstants : balance_constants_ref();
    if (!is_hooks && row->second.conv == "hasComponent") {
        if (row->second.paths.empty()) return done(std::nullopt, registry + "." + field + " of " + (*es)[i].id + ": the row has no path");
        std::string w;
        return done(Value::boolean(src_.has_member(place, row->second.paths[0], &w)), "");
    }
    if (!is_hooks && row->second.conv == "component") {
        for (const std::string& p : row->second.paths) {
            std::string w;
            if (!src_.has_member(place, p, &w)) continue;
            for (const auto& [k, v] : row->second.values)
                if (v == p) return done(Value::text(k), "");
        }
        return done(std::nullopt, registry + "." + field + " of " + (*es)[i].id + ": the entry holds none of the row's components");
    }
    std::string w;
    auto v = decode(*R.map, row->second, *f, get, refs, constants, &w, d_->rm.side);
    if (!v) *why = registry + "." + field + " of " + (*es)[i].id + ": " + w;
    return done(std::move(v), *why);
}

std::optional<RawMember> Model::raw(const std::string& registry, size_t i, const std::string& key, std::string* why) {
    auto& kept = *d_->raws;
    const auto k = std::make_tuple(registry, i, key);
    if (const auto it = kept.members.find(k); it != kept.members.end()) {
        if (!it->second) *why = kept.failed[k];
        return it->second;
    }
    auto done = [&](std::optional<RawMember> m, const std::string& w) {
        if (!m) kept.failed[k] = w;
        return kept.members.emplace(k, std::move(m)).first->second;
    };
    const std::vector<Entry>* es = entries(registry, why);
    if (!es || i >= es->size()) return done(std::nullopt, es ? "no such entry" : *why);
    json j;
    std::string w;
    if (!src_.member((*es)[i].place, key, &j, &w)) return done(std::nullopt, (*why = w));
    RawMember m;
    m.spec.name = key;
    const auto& R = d_->regs[registry];
    bool boot = false;
    if (R.map)
        for (const auto& [n, r] : R.map->rows) boot = boot || r.backend == map::Backend::Boot;
    m.spec.applies = boot ? Applies::Restart : Applies::Now;
    const std::string last = lc(key.substr(key.find_last_of('.') == std::string::npos ? 0 : key.find_last_of('.') + 1));
    m.spec.read_only = rbytes::identity(last) || last == "itemid" || last == "objectid";
    if (j.is_boolean()) m.spec.type = FieldType::Bool, m.value = Value::boolean(j.get<bool>());
    else if (j.is_number_integer() || j.is_number_unsigned()) m.spec.type = FieldType::Int, m.value = Value::integer(j.get<int64_t>());
    else if (j.is_number()) m.spec.type = FieldType::Float, m.value = Value::number(j.get<double>());
    else if (j.is_string()) {
        std::vector<std::string> names;
        const Source::EnumLookup el = src_.enum_names((*es)[i].place, key, &names);
        const std::string s = j.get<std::string>();
        if (el == Source::EnumLookup::Enum) {
            m.spec.type = FieldType::Enum, m.value = Value::text(s);
            m.spec.enum_values = std::move(names);
            if (std::find(m.spec.enum_values.begin(), m.spec.enum_values.end(), s) == m.spec.enum_values.end())
                m.spec.enum_values.push_back(s);
        } else if (el == Source::EnumLookup::Unknown && !is_none_ref(j) && s.find('-') == std::string::npos) {
            // Decoded tree without reflection enum tables: allow any name here and check against reflection on write.
            m.spec.type = FieldType::Enum, m.spec.open_enum = true, m.value = Value::text(s);
        } else {
            return done(std::nullopt, (*why = key + " is not a number, a bool or an enum on this build"));
        }
    } else {
        return done(std::nullopt, (*why = key + " is not a number, a bool or an enum on this build"));
    }
    return done(std::move(m), "");
}

std::set<std::string> Model::decoded() const { return d_->decoded; }
const map::RegMap& Model::regmap() const { return d_->rm; }
const Schema& Model::schema() const { return d_->schema; }

std::vector<std::string> Model::take_notes() {
    std::vector<std::string> out;
    out.swap(d_->notes);
    return out;
}

std::vector<std::string> Model::take_details() {
    std::vector<std::string> out;
    out.swap(d_->details);
    return out;
}

void Model::release() { src_.release(); }

void Model::map_covers(const map::RegistryMap& rm, const Place& place, const std::string& map_field, const Value& map,
                       std::map<std::string, std::string>* covers, bool adds_keys) {
    // the regmap rows that name one config of the entry (impactConfig): "shown" its one whole or fractional config, "program" the
    // config of the entry's Impact program ("programs"), "0x<id>" (or an alias) that id; a key the entry carries is that field's,
    // and (attr-gear R2, a map that adds keys) a key "0x<id>" names whether the entry carries it or not: an add of the key is the
    // named field's. A row one value with another (sameAs) is that one's: never a cover of its own.
    for (const auto& [fn, row] : rm.rows) {
        if (row.conv != "impactConfig" || row.paths.empty() || row.state != map::RowState::Mapped || !row.same_as.empty()) continue;
        std::string key;
        if (row.config == kShownConfig) {
            size_t n = 0;
            for (size_t k = 0; k < map.keys.size(); ++k) {
                std::string kind;
                if (map_cell(map, map.keys[k], &kind, nullptr) && (kind == "sint32" || kind == "float")) ++n, key = map.keys[k];
            }
            if (n != 1) continue;
        } else if (row.config == kProgramConfig) {
            json prog;
            std::string w;
            if (row.paths.size() != 2 || !src_.member(place, row.paths[1], &prog, &w) || !prog.is_string()) continue;
            const auto it = row.programs.find(lc(prog.get<std::string>()));
            if (it == row.programs.end()) continue;
            key = it->second;
        } else if (!map_key_text(config_path(row.config), &key)) {
            continue;
        } else if (adds_keys) {
            (*covers)[map_field + "." + key] = fn;
            continue;
        }
        if (map_cell(map, key, nullptr, nullptr)) (*covers)[map_field + "." + key] = fn;
    }
}

void reward_dependencies(Need& n) {
    bool wanted = n.all;
    if (const auto b = n.fields.find("balance"); b != n.fields.end())
        for (const auto& f : b->second) wanted = wanted || !knowledge_rewards::family(f).empty();
    if (wanted) {
        n.registries.insert("knowledge");
        n.fields["knowledge"].insert("kind");
        n.fields["knowledge"].insert("skillPoints");
    }
}

std::vector<std::string> Model::built_registries() const {
    std::vector<std::string> out;
    for (const auto& [reg, R] : d_->regs)
        if (R.built && !R.failed) out.push_back(reg);
    return out;
}

const std::vector<Entry>* Model::cached_entries(const std::string& registry) const {
    const auto it = d_->regs.find(registry);
    if (it == d_->regs.end() || !it->second.built || it->second.failed) return nullptr;
    return &it->second.entries;
}

bool Model::is_unavailable(const std::string& registry) const {
    const auto it = d_->regs.find(registry);
    return it != d_->regs.end() && it->second.built && it->second.unavailable;
}

bool Model::has_balance_constants() const { return d_->constants.has_value(); }

const std::map<std::string, double>* Model::cached_balance_constants() const {
    return d_->constants ? &*d_->constants : nullptr;
}

const std::map<std::string, std::vector<std::pair<KilnAssetKey, std::string>>>& Model::name_from_refs() const {
    return d_->name_from_refs;
}

void Model::seed_entries(const std::string& registry, std::vector<Entry> entries, bool unavailable) {
    auto& R = d_->regs[registry];
    R.built = true;
    R.failed = false;
    R.unavailable = unavailable;
    R.why.clear();
    if (const auto it = d_->rm.registries.find(registry); it != d_->rm.registries.end())
        R.map = &it->second, R.src = &it->second.entries;
    else
        R.src = builtin(registry);
    R.by_id = &d_->raws->ids[registry];
    R.by_id->clear();
    R.by_guid.clear();
    R.by_num.clear();
    R.field_cache.clear();
    R.entries = std::move(entries);
    for (size_t i = 0; i < R.entries.size(); ++i) {
        R.by_id->emplace(R.entries[i].id, i);
        if (!R.entries[i].guid.empty()) R.by_guid.emplace(R.entries[i].guid, i);
        const bool keep_zero_num = R.src && (R.src->kind == map::EntryKind::Arrays ||
                                             (R.src->kind == map::EntryKind::Array && !R.src->id.empty()));
        if (R.entries[i].num || keep_zero_num) R.by_num.emplace(R.entries[i].num, i);
    }
}

void Model::seed_balance_constants(std::map<std::string, double> constants) { d_->constants = std::move(constants); }

void Model::seed_decoded(const std::set<std::string>& decoded) { d_->decoded.insert(decoded.begin(), decoded.end()); }

void Model::fill_selected(const std::string& reg, const Need& requested, const std::vector<size_t>& indices,
                          std::vector<BaseModel::Entry>* decoded_entries,
                          uint32_t progress_base, uint32_t progress_span) {
    decoded_entries->clear();
    const RegistrySpec* rs = d_->schema.registry(reg);
    if (!rs || declared::is_declared_name(reg)) return;
    Need need = requested;
    reward_dependencies(need);
    std::string why;
    const std::vector<Entry>* es = entries(reg, &why);
    if (!es || d_->regs[reg].unavailable) return;
    std::set<std::string> fields;
    if (need.all)
        for (const auto& [fn, f] : rs->fields)
            if (fn.find("[]") == std::string::npos) fields.insert(fn);
    if (const auto it = need.fields.find(reg); it != need.fields.end()) fields.insert(it->second.begin(), it->second.end());
    const auto rm = d_->rm.registries.find(reg);
    std::vector<std::string> maps;
    for (const std::string& fn : fields)
        if (const FieldSpec* f = rs->field(fn); f && f->type == FieldType::Map) maps.push_back(fn);
    if (!maps.empty() && rm != d_->rm.registries.end())
        for (const auto& [fn, row] : rm->second.rows)
            if (row.conv == "impactConfig" && rs->field(fn)) fields.insert(fn);
    const auto whole = need.whole.find(reg);
    const bool traits = need.all || need.traits.count(reg);
    std::vector<std::string> active_fields;
    active_fields.reserve(fields.size());
    for (const std::string& fn : fields) {
        const FieldSpec* fs = rs->field(fn);
        if (fs && fs->name.find("[]") == std::string::npos && side_available(fs->side, d_->rm.side))
            active_fields.push_back(fn);
    }
    std::vector<std::string> all_active_fields;
    if (whole != need.whole.end() && !whole->second.empty()) {
        std::set<std::string> all_set = fields;
        for (const auto& [fn, f] : rs->fields)
            if (fn.find("[]") == std::string::npos) all_set.insert(fn);
        for (const std::string& fn : all_set) {
            const FieldSpec* fs = rs->field(fn);
            if (fs && fs->name.find("[]") == std::string::npos && side_available(fs->side, d_->rm.side))
                all_active_fields.push_back(fn);
        }
    }
    std::map<std::string, std::pair<size_t, std::string>> missing;
    size_t read_whole = 0;
    size_t done_in_reg = 0;
    const size_t total_in_reg = indices.size();
    decoded_entries->reserve(total_in_reg);
    for (const size_t i : indices) {
        if (i >= es->size()) {
            ++done_in_reg;
            continue;
        }
        BaseModel::Entry e;
        e.id = (*es)[i].id;
        const bool is_whole = whole != need.whole.end() && whole->second.count(e.id);
        if (is_whole) ++read_whole;
        const std::vector<std::string>& want = is_whole ? all_active_fields : active_fields;
        for (const std::string& fn : want) {
            std::string w;
            if (auto v = value(reg, i, fn, &w)) {
                e.fields[fn] = std::move(*v);
                continue;
            }
            auto& m = missing[fn];
            if (m.first++ == 0) m.second = w;
            else if (w == m.second) continue;
            d_->details.push_back(std::move(w));
        }
        for (const std::string& mf : maps)
            if (const auto it = e.fields.find(mf); it != e.fields.end() && rm != d_->rm.registries.end())
                map_covers(rm->second, (*es)[i].place, mf, it->second, &e.covers, rs->field(mf) && rs->field(mf)->adds_keys);
        if (reg == "drops" && e.fields.count("entries")) {
            const auto mapping = d_->rm.registries.find(reg);
            if (mapping != d_->rm.registries.end()) {
                const auto row = mapping->second.rows.find("entries");
                json root; std::string error; size_t cursor = 0;
                std::function<bool(const json&, size_t)> groups = [&](const json& node, size_t depth) {
                    if (!node.is_object() || depth > 8) return false;
                    const auto* stacks = member_ci(node, "stacks");
                    const auto* children = member_ci(node, "groups");
                    if ((stacks && !stacks->is_array()) || (children && !children->is_array())) return false;
                    const size_t n = stacks ? stacks->size() : 0;
                    if (cursor + n > kMaxWalk) return false;
                    e.drop_groups.emplace_back(cursor, n); cursor += n;
                    if (children) for (const auto& child : *children) if (!groups(child, depth + 1)) return false;
                    return true;
                };
                if (row == mapping->second.rows.end() || row->second.paths.empty() ||
                    !src_.member((*es)[i].place, row->second.paths.front(), &root, &error) || !groups(root, 0) ||
                    e.fields.at("entries").list.size() != cursor) e.drop_groups.clear();
            }
        }
        if (traits) {
            std::string w;
            auto has = [&](const char* f) {
                auto v = value(reg, i, f, &w);
                return v && ((v->kind == Value::Bool && v->b) || (v->numeric() && v->as_double() > 1));
            };
            if (reg == "items") {
                if (has("hasDamage")) e.traits.insert("weapon");
                if (has("hasArmor")) e.traits.insert("armor");
                if (has("maxStack")) e.traits.insert("stackable");
            } else if (reg == "recipes") {
                json j;
                if (src_.member((*es)[i].place, "isCookingRecipe", &j, &w) && j.is_boolean() && j.get<bool>()) e.traits.insert("cooking");
                if (src_.member((*es)[i].place, "isUpgrade", &j, &w) && j.is_boolean() && j.get<bool>()) e.traits.insert("upgrade");
            } else if (reg == "creatures" || reg == "impacts") {
                if (auto v = value(reg, i, "kind", &w); v && v->kind == Value::Text) e.traits.insert(v->t);
            } else if (reg == "skills") {
                if (auto v = value(reg, i, "kind", &w); v && v->kind == Value::Text && v->t == "active") e.traits.insert("active");
                if (auto v = value(reg, i, "maxLevel", &w); v && v->numeric() && v->as_double() > 0) e.traits.insert("leveled");
                if (auto v = value(reg, i, "amountPerLevel", &w); v && v->numeric()) e.traits.insert("grows");
                if (auto v = value(reg, i, "amount", &w); v && v->numeric()) e.traits.insert("gives");
            } else if (reg == "stations") {
                if (auto v = value(reg, i, "npc", &w); v && v->kind == Value::Bool && v->b) e.traits.insert("npc");
            } else if (reg == "fishing") {
                if (auto v = value(reg, i, "kind", &w); v && v->kind == Value::Text) e.traits.insert(v->t);
                if (auto v = value(reg, i, "isFish", &w); v && v->kind == Value::Bool && v->b) e.traits.insert("fish");
            }
            if (const auto ck = need.components.find(reg); ck != need.components.end() && !ck->second.empty() &&
                (*es)[i].place.type == "keen::ecs::TemplateResource" && (*es)[i].place.element < 0) {
                json comps;
                std::string cw;
                if (src_.member((*es)[i].place, "components", &comps, &cw) && comps.is_array())
                    for (const json& c : comps) {
                        if (!c.is_object() || !c.contains("$type") || !c["$type"].is_string()) continue;
                        std::string t = c["$type"].get<std::string>();
                        if (const size_t ns = t.rfind("::"); ns != std::string::npos) t = t.substr(ns + 2);
                        const std::string key = kind_key(t);
                        for (const std::string& want_c : ck->second)
                            if (kind_key(want_c) == key) e.traits.insert("component:" + want_c);
                    }
            }
            if (const auto rit = d_->rm.registries.find(reg); rit != d_->rm.registries.end())
                for (const auto& [trait, comps] : rit->second.entries.trait_components)
                    for (const std::string& c : comps) {
                        if (src_.has_member((*es)[i].place, c, &w)) {
                            e.traits.insert(trait);
                            break;
                        }
                    }
        }
        decoded_entries->push_back(std::move(e));
        ++done_in_reg;
        if (progress_span && total_in_reg && ((done_in_reg & 63u) == 0 || done_in_reg == total_in_reg)) {
            const uint32_t adv = static_cast<uint32_t>((static_cast<uint64_t>(done_in_reg) * progress_span) / total_in_reg);
            base_progress::decode_progress().set_done(progress_base + adv);
        }
    }
    for (const auto& [fn, m] : missing)
        d_->note(reg + "." + fn + " has no value in " + std::to_string(m.first) + " of " + std::to_string(fields.count(fn) ? es->size() : read_whole) +
                 " entries on this build (the first: " + m.second + "); an edit of those composes over no value (each is in kiln.log with "
                 "\"log_level\": \"debug\")");
}

void Model::fill_registry_meta(const std::string& reg, BaseModel* out) {
    const RegistrySpec* rs = d_->schema.registry(reg);
    if (!rs) return;
    auto& dst = out->registries[reg];
    const auto it = d_->regs.find(reg);
    const bool has_reg = it != d_->regs.end();
    if (has_reg && it->second.by_id) {
        for (const auto& [rid, build] : d_->rm.build.aliases.removed) {
            const size_t bar = rid.find('|');
            if (bar == std::string::npos || rid.substr(0, bar) != reg) continue;
            BaseModel::Entry e;
            e.id = rid.substr(bar + 1);
            e.removed_in = build;
            if (!it->second.by_id->count(e.id)) dst.push_back(std::move(e));
        }
    }
    if (const auto rm = d_->rm.registries.find(reg); rm != d_->rm.registries.end()) {
        for (const auto& [fn, r] : rm->second.rows) {
            const FieldSpec* spec = rs->field(fn);
            if (spec && !side_available(spec->side, d_->rm.side)) continue;
            if (r.paths.empty() || r.backend == map::Backend::None || fn.find("[]") != std::string::npos) continue;
            std::string key, err;
            if (!raw_key(r.paths[0], &key, &err)) continue;
            const bool converted = r.conv == "formula" || r.conv == "enum" || r.conv == "optionalEnum" || r.conv == "flags" || r.conv == "impactConfig" ||
                                   r.conv == "ref" || r.conv == "refList" || r.conv == "unlock" || r.conv == "stackCount" || r.conv == "list" ||
                                   r.conv == "inventoryWalk" || r.conv == "eventTime" || r.conv == "position";
            out->raw_cover[reg][key] = {fn, converted};
        }
        for (const auto& [fn, r] : rm->second.rows)
            if (!r.same_as.empty() && r.state == map::RowState::Mapped && rs->field(fn) && rs->field(r.same_as))
                if (const auto t = rm->second.rows.find(r.same_as); t != rm->second.rows.end() && t->second.state == map::RowState::Mapped)
                    out->same_as[reg][fn] = r.same_as;
    }
}

void Model::attach_raw_resolver(BaseModel* out) {
    out->raw = [kept = std::shared_ptr<const Impl::Raws>(d_->raws)](const std::string& registry, const std::string& id, const std::string& key,
                                                                    std::string* why) -> std::optional<RawMember> {
        const auto r = kept->ids.find(registry);
        if (r == kept->ids.end()) return *why = "no game data was read for " + registry, std::nullopt;
        const auto e = r->second.find(id);
        if (e == r->second.end()) return *why = "no game entry " + id, std::nullopt;
        const auto k = std::make_tuple(registry, e->second, key);
        const auto it = kept->members.find(k);
        if (it == kept->members.end()) return *why = "not read in this start", std::nullopt;
        if (!it->second)
            if (const auto f = kept->failed.find(k); f != kept->failed.end()) *why = f->second;
        return it->second;
    };
}

const map::EntrySource* builtin_entry_source(const std::string& registry) { return builtin(registry); }

bool read_resource_identity(Source& src, const map::EntrySource& es, const KilnAssetKey& key,
                            const std::vector<std::string>& name_from_paths, ResourceIdentity* out, std::string* why) {
    *out = ResourceIdentity{};
    const Place p{key, es.resource_type, "", -1};
    bool holds = es.with_component.empty();
    for (size_t c = 0; !holds && c < es.with_component.size(); ++c) {
        std::string w;
        holds = src.has_member(p, es.with_component[c], &w);
    }
    out->included = holds;
    if (!holds) return true;
    json j;
    std::string e1;
    if (!es.name.empty() && src.member(p, es.name, &j, &e1) && j.is_string()) out->name = j.get<std::string>();
    if (!es.guid.empty()) {
        if (src.member(p, es.guid, &j, &e1) && !is_none_ref(j)) out->guid = lc(j.get<std::string>());
    } else {
        out->guid = lc(guid_text(key.guid));
    }
    double n = 0;
    if (!es.id.empty() && src.member(p, es.id, &j, &e1) && number_of(j, &n)) out->num = static_cast<uint32_t>(n);
    else if (es.id.empty()) out->num = fnv1a(key.guid, 16);
    if (!es.key_member.empty() && src.member(p, es.key_member, &j, &e1) && number_of(j, &n)) out->key_member = static_cast<uint32_t>(n);
    for (const std::string& nf : name_from_paths) {
        const size_t dot = nf.find('.');
        std::string comp = dot == std::string::npos ? nf : nf.substr(0, dot);
        if (const size_t ns = comp.rfind("::"); ns != std::string::npos) comp = comp.substr(ns + 2);
        const std::string path = comp + (dot == std::string::npos ? "" : nf.substr(dot));
        json ref;
        std::string e;
        if (src.member(p, path, &ref, &e) && !is_none_ref(ref))
            out->name_from_refs.emplace_back(nf, lc(ref.get<std::string>()));
    }
    (void)why;
    return true;
}

void Model::fill(const Need& requested, BaseModel* out) {
    Need need = requested;
    reward_dependencies(need);
    std::set<std::string> regs = need.registries;
    if (need.all)
        for (const auto& [n, r] : d_->schema.registries) regs.insert(n);
    for (const auto& [n, f] : need.fields) regs.insert(n);
    std::vector<std::string> active_regs;
    active_regs.reserve(regs.size());
    for (const std::string& reg : regs) {
        const RegistrySpec* rs = d_->schema.registry(reg);
        if (!rs || declared::is_declared_name(reg)) continue;  // G13: a declared registry's entries are the Host's
        active_regs.push_back(reg);
    }
    constexpr uint32_t kUnitsPerReg = 1000u;
    base_progress::Scope progress(base_progress::decode_progress(),
                                  static_cast<uint32_t>(active_regs.size()) * kUnitsPerReg);
    for (size_t ri = 0; ri < active_regs.size(); ++ri) {
        const std::string& reg = active_regs[ri];
        const uint32_t reg_base = static_cast<uint32_t>(ri) * kUnitsPerReg;
        std::string why;
        const std::vector<Entry>* es = entries(reg, &why);
        if (!es) {
            d_->note("registry " + why + ": its entries are not read in this start; edits naming them are refused");
            progress.set_done(reg_base + kUnitsPerReg);
            continue;
        }
        if (d_->regs[reg].unavailable) {
            out->registries[reg];
            progress.set_done(reg_base + kUnitsPerReg);
            continue;
        }
        progress.set_done(reg_base + 250u);
        std::vector<size_t> all_idx(es->size());
        for (size_t i = 0; i < es->size(); ++i) all_idx[i] = i;
        fill_selected(reg, need, all_idx, &out->registries[reg], reg_base + 250u, 750u);
        fill_registry_meta(reg, out);
        // the Advanced tier's raw members, resolved now (the source is released before compose asks)
        if (const auto rk = need.raw.find(reg); rk != need.raw.end())
            for (size_t i = 0; i < es->size(); ++i)
                for (const std::string& k : rk->second) {
                    std::string w;
                    raw(reg, i, k, &w);
                }
        progress.set_done(reg_base + kUnitsPerReg);
    }
    attach_raw_resolver(out);
    progress.mark_complete();
}

void Model::id_table(std::map<std::string, std::string>* ids, std::map<std::string, uint32_t>* nums) const {
    for (const auto& [reg, R] : d_->regs) {
        if (R.failed) continue;
        for (const Entry& e : R.entries) {
            (*ids)[reg + "|" + e.id] = e.guid;
            (*nums)[reg + "|" + e.id] = e.num;
        }
    }
}

void Model::list_all() {
    std::string why;
    for (const auto& [n, r] : d_->schema.registries) entries(n, &why);
    for (const char* builtin_table : {"templates", "perks", "inputCategories"}) entries(builtin_table, &why);
}

json Model::id_table_json() const {
    json regs = json::object();
    for (const auto& [reg, R] : d_->regs) {
        if (R.failed || R.entries.empty()) continue;
        json t = json::object();
        for (const Entry& e : R.entries) t[e.guid.empty() ? "#" + std::to_string(e.num) : e.guid] = e.id;
        regs[reg] = std::move(t);
    }
    return {{"format", 1}, {"side", d_->rm.side}, {"exeSha256", d_->rm.exe_sha256}, {"decoder", kDecoderVersion}, {"registries", std::move(regs)}};
}

// ---- what the stage needs ----
std::string component_trait_kind(const std::string& trait) {
    static const std::string prefix = "component:";
    return trait.size() > prefix.size() && trait.compare(0, prefix.size(), prefix) == 0 ? trait.substr(prefix.size()) : std::string();
}

Need needs_of(const Schema& schema, const std::vector<ModInput>& mods) {
    Need n;
    bool refs = false;
    for (const ModInput& m : mods) {
        if (m.code) n.all = true;
        for (const Batch& b : m.batches)
            for (const Edit& e : b.edits) {
                n.registries.insert(e.registry);
                auto& f = n.fields[e.registry];
                if (e.entry == EntryOp::Add || e.entry == EntryOp::Remove) refs = true;
                if (e.entry == EntryOp::Add) {
                    if (!e.like.empty()) n.whole[e.registry].insert(lc(e.like));
                    for (const auto& [k, v] : e.add_fields) f.insert(k);
                }
                if (e.element.on) f.insert(e.element.list);
                else if (e.map_key) f.insert(generic_path(e.field));  // a raw map's key (dev.32 R2d): its map
                else if (!e.field.empty()) f.insert(e.field);
                for (const RawWrite& r : e.raw) n.raw[e.registry].insert(r.key);
                if (e.select.where.is_object())
                    for (auto it = e.select.where.begin(); it != e.select.where.end(); ++it) f.insert(it.key());
                if (!e.select.has.empty() || !e.select.has_not.empty()) n.traits.insert(e.registry);
                for (const auto* names : {&e.select.has, &e.select.has_not})
                    for (const std::string& t : *names)
                        if (const std::string kind = component_trait_kind(t); !kind.empty()) n.components[e.registry].insert(kind);
            }
    }
    reward_dependencies(n);
    if (refs || n.all)
        for (const auto& [name, reg] : schema.registries)
            for (const auto& [fname, f] : reg.fields) {
                if (fname.find("[]") != std::string::npos) continue;
                bool r = (f.type == FieldType::Id || (f.type == FieldType::List && f.element == FieldType::Id)) && schema.registry(f.ref);
                if (f.type == FieldType::List && f.element == FieldType::Struct)
                    for (const FieldSpec& leaf : f.element_fields) r = r || (leaf.type == FieldType::Id && schema.registry(leaf.ref));
                if (r) n.fields[name].insert(fname), n.registries.insert(name);
            }
    // G13: a declared registry's entries are the Host's (declared.h), never decoded from the game: no part of the base read
    for (auto it = n.registries.begin(); it != n.registries.end();) it = declared::is_declared_name(*it) ? n.registries.erase(it) : std::next(it);
    std::erase_if(n.fields, [](const auto& kv) { return declared::is_declared_name(kv.first); });
    std::erase_if(n.whole, [](const auto& kv) { return declared::is_declared_name(kv.first); });
    std::erase_if(n.raw, [](const auto& kv) { return declared::is_declared_name(kv.first); });
    std::erase_if(n.components, [](const auto& kv) { return declared::is_declared_name(kv.first); });
    for (auto it = n.traits.begin(); it != n.traits.end();) it = declared::is_declared_name(*it) ? n.traits.erase(it) : std::next(it);
    for (auto& [reg, fields] : n.fields) {  // keep only the schema's fields (a where key may be a raw path or a typo: compose says so)
        const RegistrySpec* rs = schema.registry(reg);
        for (auto it = fields.begin(); it != fields.end();) it = rs && rs->field(*it) ? std::next(it) : fields.erase(it);
    }
    return n;
}

bool bytes_member(const void* data, size_t len, const std::string& type, const std::string& path, json* out, std::string* why) {
    rbytes::Node root;
    if (!rbytes::root(data, len, type, &root, why)) return false;
    if (std::string m; raw_path(path, &m)) return raw_member(data, len, root, m, out, why);
    return rbytes::member(root, path, out, why);
}

bool bytes_span(const void* data, size_t len, const std::string& type, const std::string& path, size_t* offset, size_t* size, std::string* why) {
    rbytes::Node root;
    return rbytes::root(data, len, type, &root, why) && rbytes::span(root, path, offset, size, why);
}

// ---- the GUID of a mod's entry (Sha1: registry/sha1.h) ----

std::string added_guid(const std::string& registry, const std::string& kiln_id) {
    static const uint8_t ns[16] = {0x6f, 0x6d, 0x2a, 0x44, 0x53, 0xc1, 0x5c, 0x52, 0x9d, 0x51, 0x0a, 0x3c, 0x6e, 0x1f, 0x2b, 0x77};
    std::vector<uint8_t> msg(ns, ns + 16);
    const std::string name = "registry:" + registry + ":" + kiln_id;
    msg.insert(msg.end(), name.begin(), name.end());
    auto d = Sha1{}.digest(msg);
    d[6] = static_cast<uint8_t>((d[6] & 0x0f) | 0x50);
    d[8] = static_cast<uint8_t>((d[8] & 0x3f) | 0x80);
    static constexpr char hx[] = "0123456789abcdef";
    std::string s;
    for (int i = 0; i < 16; ++i) {
        if (i == 4 || i == 6 || i == 8 || i == 10) s += '-';
        s += hx[d[static_cast<size_t>(i)] >> 4];
        s += hx[d[static_cast<size_t>(i)] & 15];
    }
    return s;
}

}  // namespace kc::registry::model
