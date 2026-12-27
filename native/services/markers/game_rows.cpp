// SPDX-License-Identifier: MIT
// kiln.markers.map v2: rules on the game's own map rows (game_rows.h). Pure: no game memory is reached from here except
// through the pointer the glue hands apply_game_rules under its fault guard.
#include "game_rows.h"
#include <cstdio>

#include <algorithm>
#include <cstring>

namespace kmk {

namespace {
double unfixed(const uint8_t* p) {  // the entry's signed 32.32 metres
    int64_t v = 0;
    std::memcpy(&v, p, 8);
    return static_cast<double>(v) / 4294967296.0;
}
}  // namespace

const GameRule* RuleSet::find(uint32_t type) const {
    auto it = std::lower_bound(rules.begin(), rules.end(), type, [](const GameRule& r, uint32_t t) { return r.type < t; });
    return it != rules.end() && it->type == type ? &*it : nullptr;
}

KilnResult check_game_rules(const KilnMarkerGameRule* rules, uint32_t n, bool (*known)(uint32_t, void*), void* user) {
    if (n && !rules) return KILN_ERR_INVALID_ARGUMENT;
    if (n > KILN_MARKERS_MAP_RULES_MAX) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<uint32_t> types;
    types.reserve(n);
    for (uint32_t i = 0; i < n; ++i) {
        const KilnMarkerGameRule& r = rules[i];
        if (r.size < sizeof(KilnMarkerGameRule) || !r.type) return KILN_ERR_INVALID_ARGUMENT;
        switch (r.action) {
        case KILN_MARKER_GAME_HIDE:
            if (r.value) return KILN_ERR_INVALID_ARGUMENT;
            break;
        case KILN_MARKER_GAME_SHOW:
            if (r.value < KILN_MARKER_GAME_HINT || r.value > KILN_MARKER_GAME_COMPLETED) return KILN_ERR_INVALID_ARGUMENT;
            break;
        case KILN_MARKER_GAME_RETYPE:
            if (!r.value) return KILN_ERR_INVALID_ARGUMENT;
            break;
        default:
            return KILN_ERR_INVALID_ARGUMENT;
        }
        types.push_back(r.type);
    }
    std::sort(types.begin(), types.end());
    if (std::adjacent_find(types.begin(), types.end()) != types.end()) return KILN_ERR_INVALID_ARGUMENT;
    if (known)
        for (uint32_t i = 0; i < n; ++i)
            if (rules[i].action == KILN_MARKER_GAME_RETYPE && !known(rules[i].value, user)) return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}

KilnResult GameRules::set(KilnOwner owner, const KilnMarkerGameRule* rules, uint32_t n) {
    std::lock_guard lk(mu_);
    if (retired_.count(owner)) return KILN_ERR_REVOKED;
    owned_.erase(std::remove_if(owned_.begin(), owned_.end(), [&](const Owned& o) { return o.owner == owner; }), owned_.end());
    if (n) {
        Owned o{owner, next_++, {}};
        for (uint32_t i = 0; i < n; ++i) o.rules.push_back(GameRule{rules[i].type, rules[i].action, rules[i].value});
        owned_.push_back(std::move(o));
    }
    publish_locked();
    return KILN_OK;
}

void GameRules::drop(KilnOwner owner) {
    std::lock_guard lk(mu_);
    retired_.insert(owner);
    const size_t before = owned_.size();
    owned_.erase(std::remove_if(owned_.begin(), owned_.end(), [&](const Owned& o) { return o.owner == owner; }), owned_.end());
    if (owned_.size() != before) publish_locked();
}

void GameRules::clear() {
    std::lock_guard lk(mu_);
    owned_.clear();
    publish_locked();
}

std::shared_ptr<const RuleSet> GameRules::get() const {
    std::lock_guard lk(mu_);
    return set_;
}

void GameRules::publish_locked() {
    auto s = std::make_shared<RuleSet>();
    // owned_ is in set order: a later owner's rule for a type replaces an earlier one
    for (const Owned& o : owned_)
        for (const GameRule& r : o.rules) {
            auto it = std::find_if(s->rules.begin(), s->rules.end(), [&](const GameRule& x) { return x.type == r.type; });
            if (it == s->rules.end())
                s->rules.push_back(r);
            else
                *it = r;
        }
    std::sort(s->rules.begin(), s->rules.end(), [](const GameRule& a, const GameRule& b) { return a.type < b.type; });
    for (const GameRule& r : s->rules) {
        s->show = s->show || r.action == KILN_MARKER_GAME_SHOW;
        s->retype = s->retype || r.action == KILN_MARKER_GAME_RETYPE;
    }
    set_ = std::move(s);
}

bool GameVisibility::valid() const {
    for (size_t i = 0; i < bytes.size(); ++i)
        for (size_t j = 0; j < i; ++j)
            if (bytes[i] == bytes[j]) return false;
    return true;
}

bool GameVisibility::from_game(uint8_t byte, uint32_t* value) const {
    for (uint32_t i = 0; i < bytes.size(); ++i)
        if (bytes[i] == byte) { *value = i; return true; }
    return false;
}

uint64_t apply_game_rules(uint8_t* data, uint64_t game, uint64_t total, const MapLayout& l, uint32_t tag,
                          const RuleSet& rules, const GameVisibility& visibility, uint64_t* kept,
                          std::vector<GameRowInfo>* info, MarkerRulePass* marks) {
    const uint32_t size = l.entry_size;
    if (!visibility.valid()) return kGameRowsRefused;
    for (uint64_t i = 0; i < game; ++i) {
        uint32_t value = 0;
        if (!visibility.from_game(data[i * size + l.visibility], &value)) return kGameRowsRefused;
    }
    if (info) info->clear();
    if (marks && !marks->active()) marks = nullptr;
    if (marks) marks->begin(static_cast<size_t>(game));
    uint64_t out = 0;
    for (uint64_t i = 0; i < game; ++i) {
        uint8_t* e = data + i * size;
        uint32_t type = 0, loca = 0;
        std::memcpy(&type, e + l.type, 4);
        if (tag + 4 <= size) std::memcpy(&loca, e + tag, 4);
        uint32_t vis = 0;
        visibility.from_game(e[l.visibility], &vis); // preflight above succeeded; snapshots expose public ordinals
        GameRowInfo row{type, type, vis, 0, loca, unfixed(e + l.position), unfixed(e + l.position + 8), unfixed(e + l.z), 0, 0, false, {}};
        if (l.entity >= 0 && static_cast<uint64_t>(l.entity) + 4 <= size) {
            std::memcpy(&row.entity, e + l.entity, 4);
            row.identity_known = true;
        }
        if (l.name_loca >= 0 && static_cast<uint64_t>(l.name_loca) + 4 <= size)
            std::memcpy(&row.name_loca, e + l.name_loca, 4);
        const GameRule* r = rules.find(type);
        bool keep = true;
        if (r && r->action == KILN_MARKER_GAME_HIDE) {
            keep = false;
        } else if (vis == KILN_MARKER_GAME_HIDDEN) {
            // a hidden row is listed only while a SHOW rule is set (the mid at the replicate's hidden test)
            keep = r && r->action == KILN_MARKER_GAME_SHOW;
            if (keep) {
                e[l.visibility] = visibility.to_game(r->value);
                row.flags |= KILN_MARKER_GAME_ROW_SHOWN;
            }
        } else if (r && r->action == KILN_MARKER_GAME_RETYPE) {
            std::memcpy(e + l.type, &r->value, 4);
            row.shown_type = r->value;
            row.flags |= KILN_MARKER_GAME_ROW_RETYPED;
        }
        const MarkerLook* look =
            keep && marks ? marks->decide(static_cast<size_t>(i), MarkerFacts{row.entity, type, loca, vis, row.x, row.y, row.z}) : nullptr;
        if (look && (look->look & KILN_MARKER_LOOK_HIDE)) {
            keep = false;
        } else if (look) {
            if (look->title && l.has_label()) {
                const uint64_t len = look->title->title_len;
                std::memcpy(e + l.label, &look->title->title, 8);
                std::memcpy(e + l.label + 8, &len, 8);
                std::memcpy(e + l.label_hash, &look->title->title_hash, 8);
            }
            if (look->color && l.has_color()) e[l.color] = look->color->scheme;
        }
        if (!keep) {
            row.flags = KILN_MARKER_GAME_ROW_REMOVED;
            row.shown_type = 0;
        } else {
            if (out != i) std::memmove(data + out * size, e, size);
            if (look) marks->place(static_cast<size_t>(out), static_cast<size_t>(i));
            ++out;
        }
        if (info) info->push_back(row);
    }
    *kept = out;
    // kiln.markers' own rows follow the kept ones
    if (out != game && total > game) std::memmove(data + out * size, data + game * size, (total - game) * size);
    return out + (total - game);
}

uint64_t GameRowPass::apply(uint8_t* data, uint64_t game, uint64_t total, const MapLayout& l, uint32_t tag,
                            const RuleSet& rules, const GameVisibility& visibility, uint64_t* kept, bool* changed,
                            MarkerRulePass* marks) {
    *changed = false;
    if (game > total || total > l.capacity || !l.entry_size) return kGameRowsRefused;
    const size_t bytes = static_cast<size_t>(game) * l.entry_size;
    // An empty freshly refilled list is indistinguishable from a previous all-hidden result: never resurrect rows
    // from that case. The next nonempty refill supplies the original rows again.
    const bool same = game && have_after_ && after_.size() == bytes && std::memcmp(data, after_.data(), bytes) == 0;
    std::vector<uint8_t> source;
    if (same) source = source_;
    else if (bytes) source.assign(data, data + bytes);
    const uint64_t original = source.size() / l.entry_size;
    if (original > l.capacity) return kGameRowsRefused;
    const uint64_t tail = std::min<uint64_t>(total - game, l.capacity - original);
    std::vector<uint8_t> work = source;
    if (tail) work.insert(work.end(), data + bytes, data + bytes + static_cast<size_t>(tail) * l.entry_size);
    std::vector<GameRowInfo> info;
    const uint64_t count = apply_game_rules(work.data(), original, original + tail, l, tag, rules, visibility, kept, &info, marks);
    if (count == kGameRowsRefused) return count; // neither the game nor the remembered source changes on a refusal
    std::vector<Look> looks;
    for (uint64_t i = 0; i < *kept; ++i) {
        const uint8_t* e = work.data() + i * l.entry_size;
        Look look{};
        std::memcpy(&look.type, e + l.type, sizeof look.type);
        look.visibility = e[l.visibility];
        if (tag + sizeof look.loca <= l.entry_size) std::memcpy(&look.loca, e + tag, sizeof look.loca);
        if (marks && marks->active() && i < marks->slots().size())
            if (const MarkerLook* m = marks->slots()[i]; m && m->title) look.title = m->title->title_hash;
        looks.push_back(look);
    }
    *changed = looks != looks_;
    if (count) std::memcpy(data, work.data(), static_cast<size_t>(count) * l.entry_size);
    source_ = std::move(source);
    const size_t after_bytes = static_cast<size_t>(*kept) * l.entry_size;
    after_.assign(work.begin(), work.begin() + after_bytes);
    looks_ = std::move(looks);
    info_ = std::move(info);
    have_after_ = true;
    return count;
}

void GameRowPass::clear() {
    source_.clear(); after_.clear(); looks_.clear(); info_.clear(); have_after_ = false;
}

std::string game_row_display_name(uint32_t type, std::string_view localized, std::string_view alias) {
    if (!localized.empty()) return std::string(localized);
    if (!alias.empty()) {
        std::string name(alias);
        bool upper = true;
        for (char& c : name) {
            if (c == '_' || c == '-') c = ' ';
            else if (upper && c >= 'a' && c <= 'z') c -= 'a' - 'A';
            upper = c == ' ';
        }
        return name;
    }
    char derived[48];
    std::snprintf(derived, sizeof derived, "Map marker %08x", type);
    return derived;
}

KilnResult GameRowsSnapshot::copy_detail(KilnMarkerGameRowDetail* rows, uint32_t capacity, uint32_t* count, uint64_t* step) const {
    if (!count || (capacity && (!rows || rows[0].size < sizeof(KilnMarkerGameRowDetail)))) return KILN_ERR_INVALID_ARGUMENT;
    std::shared_ptr<const List> l;
    { std::lock_guard lk(mu_); l = list_; }
    *count = 0;
    if (step) *step = l ? l->step : 0;
    if (!l) return KILN_OK;
    for (const auto& row : l->rows) if (!row.identity_known) return KILN_ERR_UNAVAILABLE;
    *count = static_cast<uint32_t>(l->rows.size());
    if (!capacity) return KILN_OK;
    const uint32_t stride = rows[0].size;
    for (uint32_t i = 0; i < capacity && i < *count; ++i) {
        const auto& r = l->rows[i];
        KilnMarkerGameRowDetail v{};
        v.size = stride;
        v.entity = r.entity;
        v.marker = {sizeof(KilnMarkerGameRow), r.type, r.shown_type, r.visibility, r.flags, r.loca_id, {r.x, r.y, r.z}};
        const std::string name = game_row_display_name(r.type, r.display_name, {});
        size_t n = std::min(name.size(), sizeof(v.display_name) - 1);
        if (n < name.size()) while (n && (static_cast<unsigned char>(name[n]) & 0xc0u) == 0x80u) --n;
        std::memcpy(v.display_name, name.data(), n);
        auto* out = reinterpret_cast<uint8_t*>(rows) + size_t(i) * stride;
        std::memcpy(out, &v, sizeof v);
    }
    return KILN_OK;
}

void GameRowsSnapshot::publish(std::vector<GameRowInfo> rows, uint64_t step) {
    if (rows.size() > KILN_MARKERS_MAP_ROWS_MAX) rows.resize(KILN_MARKERS_MAP_ROWS_MAX);
    auto l = std::make_shared<List>();
    l->rows = std::move(rows);
    l->step = step;
    std::lock_guard lk(mu_);
    list_ = std::move(l);
}

void GameRowsSnapshot::clear() {
    std::lock_guard lk(mu_);
    list_.reset();
}

KilnResult GameRowsSnapshot::copy(KilnMarkerGameRow* rows, uint32_t capacity, uint32_t* count, uint64_t* step) const {
    if (!count || (capacity && (!rows || rows[0].size < sizeof(KilnMarkerGameRow)))) return KILN_ERR_INVALID_ARGUMENT;
    std::shared_ptr<const List> l;
    {
        std::lock_guard lk(mu_);
        l = list_;
    }
    *count = l ? static_cast<uint32_t>(l->rows.size()) : 0;
    if (step) *step = l ? l->step : 0;
    if (!l || !capacity) return KILN_OK;
    const uint32_t stride = rows[0].size;
    const uint32_t n = std::min<uint32_t>(capacity, *count);
    for (uint32_t i = 0; i < n; ++i) {
        auto* out = reinterpret_cast<KilnMarkerGameRow*>(reinterpret_cast<uint8_t*>(rows) + static_cast<size_t>(i) * stride);
        const GameRowInfo& r = l->rows[i];
        KilnMarkerGameRow v{};
        v.size = stride;
        v.type = r.type;
        v.shown_type = r.shown_type;
        v.visibility = r.visibility;
        v.flags = r.flags;
        v.loca_id = r.loca_id;
        v.position = KilnVec3{r.x, r.y, r.z};
        std::memcpy(out, &v, sizeof v);
    }
    return KILN_OK;
}

GameRules& game_rules() {
    static GameRules* r = new GameRules;
    return *r;
}

GameRowsSnapshot& game_snapshot() {
    static GameRowsSnapshot* s = new GameRowsSnapshot;
    return *s;
}

}  // namespace kmk
