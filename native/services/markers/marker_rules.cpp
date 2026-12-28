// SPDX-License-Identifier: MIT
// gate: exempt kiln record (kiln.markers.map's rules, copied from and to the caller's own structs; no game memory)
// kiln.markers.map v5: rules for single markers (marker_rules.h). Pure.
#include "marker_rules.h"

#include <algorithm>
#include <cmath>
#include <cstring>

#include "map_list.h"
#include "text.h"

namespace kmk {

namespace {
// kiln-game-value: not a game value: the edge in metres of Kiln's own search cells for rules by place
constexpr double kCell = 64.0;
// kiln-game-value: not a game value: a place with a larger radius is tried for every row instead of being put in cells
constexpr double kCellRadiusMax = 4 * kCell;
// kiln-game-value: not a game value: Kiln's own bound on a sane coordinate in metres (far beyond the game's map)
constexpr double kCoordinateMax = 1e7;

constexpr uint32_t kMatchAll = KILN_MARKER_MATCH_ENTITY | KILN_MARKER_MATCH_POSITION | KILN_MARKER_MATCH_TYPE |
                               KILN_MARKER_MATCH_LOCA | KILN_MARKER_MATCH_VISIBILITY;
constexpr uint32_t kPicture = KILN_MARKER_LOOK_ICON | KILN_MARKER_LOOK_IMAGE | KILN_MARKER_LOOK_KEEP_ICON;
constexpr uint32_t kLookAll = KILN_MARKER_LOOK_HIDE | kPicture | KILN_MARKER_LOOK_TITLE | KILN_MARKER_LOOK_COLOR |
                              KILN_MARKER_LOOK_FADE | KILN_MARKER_LOOK_SIZE;
constexpr uint32_t kVisibilityAll = (1u << (KILN_MARKER_GAME_COMPLETED + 1)) - 1;

int64_t cell(double v) { return static_cast<int64_t>(std::floor(v / kCell)); }
bool coordinate(double v) { return std::isfinite(v) && std::fabs(v) <= kCoordinateMax; }
}  // namespace

// ---- the rules' check ---------------------------------------------------------------------------------------------------

KilnResult check_marker_rules(const KilnMarkerRule* rules, uint32_t n, bool (*known)(uint32_t, void*), void* user) {
    if (n && !rules) return KILN_ERR_INVALID_ARGUMENT;
    if (n > KILN_MARKERS_MAP_MARKER_RULES_MAX) return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t i = 0; i < n; ++i) {
        const KilnMarkerRule& r = rules[i];
        if (r.size < sizeof(KilnMarkerRule) || !r.match || (r.match & ~kMatchAll) || !r.look || (r.look & ~kLookAll))
            return KILN_ERR_INVALID_ARGUMENT;
        const uint32_t picture = r.look & kPicture;
        if ((picture & (picture - 1)) || ((r.look & KILN_MARKER_LOOK_HIDE) && r.look != KILN_MARKER_LOOK_HIDE))
            return KILN_ERR_INVALID_ARGUMENT;
        if (((r.match & KILN_MARKER_MATCH_ENTITY) && !r.entity) || ((r.match & KILN_MARKER_MATCH_TYPE) && !r.type) ||
            ((r.match & KILN_MARKER_MATCH_LOCA) && !r.loca_id))
            return KILN_ERR_INVALID_ARGUMENT;
        if ((r.match & KILN_MARKER_MATCH_VISIBILITY) && (!r.visibility || (r.visibility & ~kVisibilityAll)))
            return KILN_ERR_INVALID_ARGUMENT;
        if ((r.match & KILN_MARKER_MATCH_POSITION) &&
            (!coordinate(r.position.x) || !coordinate(r.position.z) || !std::isfinite(r.radius) || !(r.radius > 0)))
            return KILN_ERR_INVALID_ARGUMENT;
        if ((r.look & KILN_MARKER_LOOK_FADE) && !(r.opacity >= 0 && r.opacity <= 1)) return KILN_ERR_INVALID_ARGUMENT;
        if ((r.look & KILN_MARKER_LOOK_SIZE) && !(std::isfinite(r.scale) && r.scale > 0)) return KILN_ERR_INVALID_ARGUMENT;
        if ((r.look & KILN_MARKER_LOOK_ICON) && !r.icon) return KILN_ERR_INVALID_ARGUMENT;
        if ((r.look & KILN_MARKER_LOOK_IMAGE) &&
            std::all_of(std::begin(r.image), std::end(r.image), [](uint8_t b) { return b == 0; }))
            return KILN_ERR_INVALID_ARGUMENT;
        if (r.look & KILN_MARKER_LOOK_TITLE) {
            const size_t len = strnlen(r.title, sizeof r.title);
            if (!len || len > kTextMax || text_problem(r.title, len, kTextMax)) return KILN_ERR_INVALID_ARGUMENT;
        }
    }
    if (known)
        for (uint32_t i = 0; i < n; ++i)
            if ((rules[i].look & KILN_MARKER_LOOK_ICON) && !known(rules[i].icon, user)) return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}

// ---- titles ---------------------------------------------------------------------------------------------------------------

bool MarkerTitles::intern(std::string_view text, const char** p, uint64_t* hash) {
    std::lock_guard lk(mu_);
    if (const auto it = index_.find(text); it != index_.end()) {
        *p = it->first.data();
        *hash = it->second;
        return true;
    }
    if (used_ + text.size() > kBytes) return false;
    const std::string& kept = texts_.emplace_back(text);
    used_ += kept.size();
    *hash = label_hash(kept.data(), kept.size());
    index_.emplace(std::string_view(kept), *hash);
    *p = kept.data();
    return true;
}

// ---- the rules of every owner ---------------------------------------------------------------------------------------------

namespace {
bool names_entity(const std::vector<MarkerRule>& rules) {
    return std::any_of(rules.begin(), rules.end(), [](const MarkerRule& r) { return (r.match & KILN_MARKER_MATCH_ENTITY) != 0; });
}
}  // namespace

KilnResult MarkerRules::set(KilnOwner owner, uint32_t group, const KilnMarkerRule* rules, uint32_t n, MarkerTitles* titles,
                            uint32_t* untitled) {
    *untitled = 0;
    const uint64_t world = world_.load();
    std::vector<MarkerRule> list;
    list.reserve(n);
    for (uint32_t i = 0; i < n; ++i) {
        const KilnMarkerRule& in = rules[i];
        MarkerRule r;
        r.match = in.match;
        r.look = in.look;
        r.priority = in.priority;
        r.entity = in.entity;
        r.type = in.type;
        r.loca = in.loca_id;
        r.visibility = in.visibility;
        r.x = in.position.x;
        r.z = in.position.z;
        r.radius = in.radius;
        r.opacity = in.opacity;
        r.scale = in.scale;
        r.rgba = in.rgba;
        if (r.look & KILN_MARKER_LOOK_COLOR) r.scheme = nearest_pin_color(in.rgba);
        r.icon = in.icon;
        std::memcpy(r.image.data(), in.image, r.image.size());
        r.owner = owner;
        r.group = group;
        r.index = i;
        if (r.look & KILN_MARKER_LOOK_TITLE) {
            const std::string_view text(in.title, strnlen(in.title, sizeof in.title));
            if (titles->intern(text, &r.title, &r.title_hash)) {
                r.title_len = static_cast<uint32_t>(text.size());
            } else {
                r.look &= ~static_cast<uint32_t>(KILN_MARKER_LOOK_TITLE);
                ++*untitled;
            }
        }
        list.push_back(r);
    }
    std::lock_guard lk(mu_);
    if (retired_.count(owner)) return KILN_ERR_REVOKED;
    if (world != world_.load() && names_entity(list)) return KILN_ERR_UNAVAILABLE;
    const size_t before = owned_.size();
    std::erase_if(owned_, [&](const Owned& o) { return o.owner == owner && o.group == group; });
    if (!n && owned_.size() == before) return KILN_OK;  // nothing there, nothing changes
    if (n) {
        for (MarkerRule& r : list) r.order = next_;
        owned_.push_back(Owned{owner, group, next_, std::move(list)});
        ++next_;
    }
    publish_locked();
    return KILN_OK;
}

void MarkerRules::clear_world() {
    std::lock_guard lk(mu_);
    ++world_;
    if (std::erase_if(owned_, [](const Owned& o) { return names_entity(o.rules); })) publish_locked();
}

uint64_t MarkerRules::order(KilnOwner owner, uint32_t group) const {
    std::lock_guard lk(mu_);
    for (const Owned& o : owned_)
        if (o.owner == owner && o.group == group) return o.order;
    return 0;
}

void MarkerRules::drop(KilnOwner owner) {
    std::lock_guard lk(mu_);
    retired_.insert(owner);
    if (std::erase_if(owned_, [&](const Owned& o) { return o.owner == owner; })) publish_locked();
}

std::shared_ptr<const MarkerRuleSet> MarkerRules::get() const {
    std::lock_guard lk(mu_);
    return set_;
}

void MarkerRules::publish_locked() {
    auto s = std::make_shared<MarkerRuleSet>();
    for (const Owned& o : owned_)
        for (const MarkerRule& r : o.rules)
            if (r.look) s->rules.push_back(r);  // a rule whose only change was a title past the budget changes nothing
    std::sort(s->rules.begin(), s->rules.end(), [](const MarkerRule& a, const MarkerRule& b) {
        if (a.priority != b.priority) return a.priority > b.priority;
        if (a.order != b.order) return a.order > b.order;
        return a.index > b.index;
    });
    s->index();
    any_.store(!s->rules.empty(), std::memory_order_relaxed);
    set_ = std::move(s);
    generation_.fetch_add(1, std::memory_order_release);
}

// ---- matching -------------------------------------------------------------------------------------------------------------

void MarkerRuleSet::index() {
    for (uint32_t i = 0; i < rules.size(); ++i) {
        const MarkerRule& r = rules[i];
        looks |= r.look;
        // the condition that names the fewest markers
        if (r.match & KILN_MARKER_MATCH_ENTITY) {
            by_entity_[r.entity].push_back(i);
        } else if ((r.match & KILN_MARKER_MATCH_POSITION) && r.radius <= kCellRadiusMax) {
            for (int64_t cx = cell(r.x - r.radius); cx <= cell(r.x + r.radius); ++cx)
                for (int64_t cz = cell(r.z - r.radius); cz <= cell(r.z + r.radius); ++cz) by_cell_[cell_key(cx, cz)].push_back(i);
        } else if (r.match & KILN_MARKER_MATCH_LOCA) {
            by_loca_[r.loca].push_back(i);
        } else if (r.match & KILN_MARKER_MATCH_TYPE) {
            by_type_[r.type].push_back(i);
        } else {
            others_.push_back(i);
        }
    }
}

bool MarkerRuleSet::matches(const MarkerRule& r, const MarkerFacts& f) {
    if ((r.match & KILN_MARKER_MATCH_ENTITY) && r.entity != f.entity) return false;
    if ((r.match & KILN_MARKER_MATCH_TYPE) && r.type != f.type) return false;
    if ((r.match & KILN_MARKER_MATCH_LOCA) && r.loca != f.loca) return false;
    if ((r.match & KILN_MARKER_MATCH_VISIBILITY) && !(r.visibility >> f.visibility & 1u)) return false;
    if (r.match & KILN_MARKER_MATCH_POSITION) {
        const double dx = r.x - f.x, dz = r.z - f.z;
        if (!(dx * dx + dz * dz <= r.radius * r.radius)) return false;
    }
    return true;
}

void MarkerRuleSet::decide(const MarkerFacts& f, std::vector<uint32_t>* scratch, MarkerLook* out) const {
    *out = MarkerLook{};
    scratch->clear();
    // Each index is already in priority order. In one bucket, a lower rule cannot beat an earlier
    // match for the same property, even if another bucket wins it. Sort at most five per bucket.
    const auto gather = [&](const std::vector<uint32_t>& bucket) {
        uint32_t need = looks;
        for (const uint32_t i : bucket) {
            const auto& r = rules[i];
            if (!(r.look & need) || !matches(r, f)) continue;
            scratch->push_back(i);
            if (r.look & KILN_MARKER_LOOK_HIDE) break;
            need &= ~(r.look | KILN_MARKER_LOOK_HIDE);
            if (r.look & kPicture) need &= ~kPicture;
            if (!need) break;
        }
    };
    const auto take = [&](const auto& map, auto key) {
        if (map.empty()) return;
        if (const auto it = map.find(key); it != map.end()) gather(it->second);
    };
    if (f.entity) take(by_entity_, f.entity);
    if (f.loca) take(by_loca_, f.loca);
    take(by_type_, f.type);
    if (coordinate(f.x) && coordinate(f.z)) take(by_cell_, cell_key(cell(f.x), cell(f.z)));
    gather(others_);
    std::sort(scratch->begin(), scratch->end());  // rules is in the order they count
    for (const uint32_t i : *scratch) {
        const MarkerRule& r = rules[i];
        uint32_t gives = 0;
        if (r.look & KILN_MARKER_LOOK_HIDE) {
            if (out->look) continue;  // a rule that counts before it wants the marker seen
            out->look = KILN_MARKER_LOOK_HIDE;
            out->hits[out->hit_count++] = MarkerHit{i, KILN_MARKER_LOOK_HIDE};
            return;
        }
        if ((r.look & kPicture) && !(out->look & kPicture)) {
            gives |= r.look & kPicture;
            out->picture = &r;
        }
        const uint32_t fresh = r.look & ~out->look;
        if (fresh & KILN_MARKER_LOOK_TITLE) gives |= KILN_MARKER_LOOK_TITLE, out->title = &r;
        if (fresh & KILN_MARKER_LOOK_COLOR) gives |= KILN_MARKER_LOOK_COLOR, out->color = &r;
        if (fresh & KILN_MARKER_LOOK_FADE) gives |= KILN_MARKER_LOOK_FADE, out->opacity = r.opacity;
        if (fresh & KILN_MARKER_LOOK_SIZE) gives |= KILN_MARKER_LOOK_SIZE, out->scale = r.scale;
        if (!gives) continue;
        out->look |= gives;
        out->hits[out->hit_count++] = MarkerHit{i, gives};  // each gives one of five things nobody gave before
    }
}

// ---- the step's side ------------------------------------------------------------------------------------------------------

void MarkerRulePass::use(std::shared_ptr<const MarkerRuleSet> set) {
    if (set == set_) return;
    clear();
    set_ = std::move(set);
    if (active()) scratch_.reserve(5 * kMarkerHitsMax);
}

void MarkerRulePass::begin(size_t rows) {
    if (rows_.size() < rows) rows_.resize(rows);
    count_ = rows;
    for (size_t i = 0; i < rows; ++i) rows_[i].visited = false;
    slots_.assign(rows, nullptr);
}

const MarkerLook* MarkerRulePass::decide(size_t row, const MarkerFacts& facts) {
    if (!active() || row >= count_) return nullptr;
    Row& r = rows_[row];
    r.visited = true;
    if (!r.known || !(r.facts == facts)) {
        r.facts = facts;
        set_->decide(facts, &scratch_, &r.look);
        r.known = true;
        ++decided_;
    }
    return r.look.look ? &r.look : nullptr;
}

void MarkerRulePass::place(size_t slot, size_t row) {
    if (slot < slots_.size() && row < count_ && rows_[row].visited && rows_[row].look.look) slots_[slot] = &rows_[row].look;
}

void MarkerRulePass::collect(std::vector<KilnMarkerRuleHit>* out) const {
    out->clear();
    if (!active()) return;
    for (size_t i = 0; i < count_ && i < rows_.size(); ++i) {
        const Row& row = rows_[i];
        if (!row.visited) continue;
        for (uint32_t h = 0; h < row.look.hit_count; ++h) {
            const MarkerRule& r = set_->rules[row.look.hits[h].rule];
            KilnMarkerRuleHit v{};
            v.size = sizeof v;
            v.entity = row.facts.entity;
            v.type = row.facts.type;
            v.loca_id = row.facts.loca;
            v.position = KilnVec3{row.facts.x, row.facts.y, row.facts.z};
            v.owner = r.owner;
            v.group = r.group;
            v.rule = r.index;
            v.gives = row.look.hits[h].gives;
            v.row = static_cast<uint32_t>(i);
            out->push_back(v);
        }
    }
}

void MarkerRulePass::clear() {
    set_.reset();
    rows_.clear();
    slots_.clear();
    count_ = 0;
}

// ---- the markers not found yet ----------------------------------------------------------------------------------------------

KilnResult HiddenWatch::set(KilnOwner owner, bool on) {
    std::lock_guard lk(mu_);
    if (retired_.count(owner)) return KILN_ERR_REVOKED;
    if (on)
        owners_.insert(owner);
    else
        owners_.erase(owner);
    any_.store(!owners_.empty(), std::memory_order_relaxed);
    return KILN_OK;
}

void HiddenWatch::drop(KilnOwner owner) {
    std::lock_guard lk(mu_);
    retired_.insert(owner);
    owners_.erase(owner);
    any_.store(!owners_.empty(), std::memory_order_relaxed);
}

// ---- the read ---------------------------------------------------------------------------------------------------------------

void MarkerHitsSnapshot::publish(std::vector<KilnMarkerRuleHit> hits, uint64_t step) {
    std::lock_guard lk(mu_);
    hits_ = std::move(hits);
    step_ = step;
}

void MarkerHitsSnapshot::clear() {
    std::lock_guard lk(mu_);
    hits_.clear();
    step_ = 0;
}

KilnResult MarkerHitsSnapshot::copy(KilnMarkerRuleHit* hits, uint32_t capacity, uint32_t* count, uint64_t* step) const {
    if (!count || (capacity && (!hits || hits[0].size < sizeof(KilnMarkerRuleHit)))) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(mu_);
    *count = static_cast<uint32_t>(hits_.size());
    if (step) *step = step_;
    const uint32_t stride = capacity ? hits[0].size : 0;
    for (uint32_t i = 0; i < capacity && i < *count; ++i) {
        KilnMarkerRuleHit v = hits_[i];
        v.size = stride;
        std::memcpy(reinterpret_cast<uint8_t*>(hits) + static_cast<size_t>(i) * stride, &v, sizeof v);
    }
    return KILN_OK;
}

MarkerRules& marker_rules() {
    static MarkerRules* r = new MarkerRules;
    return *r;
}
MarkerTitles& marker_titles() {
    static MarkerTitles* t = new MarkerTitles;
    return *t;
}
HiddenWatch& hidden_watch() {
    static HiddenWatch* w = new HiddenWatch;
    return *w;
}
MarkerHitsSnapshot& marker_hits() {
    static MarkerHitsSnapshot* h = new MarkerHitsSnapshot;
    return *h;
}

}  // namespace kmk
