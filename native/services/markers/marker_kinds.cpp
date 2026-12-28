// SPDX-License-Identifier: MIT
// gate: binder localMarkers (the client world's markers and the game's map kiln.markers reads on this client: here the
// marker types of a mod's own and their rows in the map filter's list; nothing the game keeps or saves)
// A mod's own marker types (marker_kinds.h).
#include "marker_kinds.h"

#include <algorithm>
#include <cmath>
#include <cstring>

#include "text.h"
#include "services/kiln_map.h"

#ifndef KILN_MARKERS_KINDS_PURE
#include "game_functions/markers.g.h"
#include "glue.h"
#endif

namespace kmk {

namespace {
constexpr uint32_t kKindFlags = KILN_MARKER_KIND_IN_FILTER | KILN_MARKER_KIND_ABOVE_FOG | KILN_MARKER_KIND_IMAGE | KILN_MARKER_KIND_DOT;
// kiln-game-value: not a game value: the sections of the map's filter a kind may name (docs/re/map.md, "The map filter's list")
constexpr uint32_t kCategoryMax = 4;

uint32_t fnv(uint32_t h, std::string_view s) {
    for (const char c : s) h = (h ^ static_cast<uint8_t>(c)) * 0x01000193u;
    return h;
}

// A fixed, NUL-terminated field of 1 to 128 bytes on one line of UTF-8.
template <size_t N>
bool field(const char (&p)[N], std::string* out) {
    const size_t n = strnlen(p, N);
    if (!n || n > kTextMax || text_problem(p, n, kTextMax)) return false;
    out->assign(p, n);
    return true;
}
}  // namespace

uint32_t kind_type_id(std::string_view key, const std::unordered_set<uint32_t>& taken) {
    uint32_t id = fnv(0x811c9dc5u, key);
    while (!id || taken.count(id)) ++id;
    return id;
}

TypeRecord kind_record(const Kind& k, const TypeRecord& base) {
    TypeRecord r = base;
    std::memcpy(r.data() + TypeField::id, &k.type, 4);
    if (k.category) r[TypeField::category] = static_cast<uint8_t>(k.category);
    r[TypeField::filterable] = (k.flags & KILN_MARKER_KIND_IN_FILTER) != 0;
    if (k.flags & KILN_MARKER_KIND_ABOVE_FOG) r[TypeField::above_fog] = 1;
    if (k.flags & KILN_MARKER_KIND_IMAGE) {
        std::memcpy(r.data() + TypeField::icon, k.image.data(), 16);
        std::memcpy(r.data() + TypeField::muted_icon, k.image.data(), 16);
    }
    if (k.flags & KILN_MARKER_KIND_DOT) {
        const uint8_t dot[4] = {static_cast<uint8_t>(k.rgba >> 24), static_cast<uint8_t>(k.rgba >> 16),
                                static_cast<uint8_t>(k.rgba >> 8), 0xff};
        std::memcpy(r.data() + TypeField::dot, dot, 4);
    }
    float size = 0;
    std::memcpy(&size, base.data() + TypeField::display_size, 4);
    size *= k.scale;
    if (std::isfinite(size) && size > 0) std::memcpy(r.data() + TypeField::display_size, &size, 4);
    return r;
}

const Kind* KindSet::find(uint32_t type) const {
    const auto it = std::lower_bound(kinds.begin(), kinds.end(), type, [](const Kind& k, uint32_t t) { return k.type < t; });
    return it != kinds.end() && it->type == type ? &*it : nullptr;
}

const TypeRecord* KindSet::record(uint32_t type) const {
    const auto it = std::lower_bound(records.begin(), records.end(), type, [](const auto& r, uint32_t t) { return r.first < t; });
    return it != records.end() && it->first == type ? it->second : nullptr;
}

// ---- the kinds of every owner ---------------------------------------------------------------------------------------------

KilnResult Kinds::add(KilnOwner owner, const KilnMarkerKind& in, const Catalog& catalog, uint32_t* type) {
    *type = 0;
    Kind k;
    if (!owner || in.size < sizeof(KilnMarkerKind) || (in.flags & ~kKindFlags) || in.category > kCategoryMax ||
        !std::isfinite(in.scale) || !(in.scale > 0) || !field(in.key, &k.key) || !field(in.name, &k.name))
        return KILN_ERR_INVALID_ARGUMENT;
    std::memcpy(k.image.data(), in.image, 16);
    if ((in.flags & KILN_MARKER_KIND_IMAGE) && k.image == std::array<uint8_t, 16>{}) return KILN_ERR_INVALID_ARGUMENT;
    const IconRow* base = catalog.by_id(in.base);
    if (!base || !(base->surfaces & KILN_MARKER_MAP)) return KILN_ERR_INVALID_ARGUMENT;
    k.base = in.base;
    k.flags = in.flags;
    k.scale = in.scale;
    k.rgba = in.rgba;
    k.category = in.category;
    k.on = in.on != 0;
    k.owner = owner;

    std::lock_guard lk(mu_);
    if (retired_.count(owner)) return KILN_ERR_REVOKED;
    const auto had = std::find_if(kinds_.begin(), kinds_.end(), [&](const Entry& e) { return e.kind.key == k.key; });
    if (had != kinds_.end() && had->kind.owner != owner) return KILN_ERR_INVALID_ARGUMENT;
    if (had == kinds_.end() && kinds_.size() >= KILN_MARKERS_MAP_KINDS_MAX) return KILN_ERR_INVALID_ARGUMENT;
    if (const auto it = ids_.find(k.key); it != ids_.end()) {
        k.type = it->second;
    } else {
        std::unordered_set<uint32_t> taken(catalog.registry_ids.begin(), catalog.registry_ids.end());
        for (const IconRow& r : catalog.rows) taken.insert(r.id);
        for (const auto& [key, id] : ids_) taken.insert(id);
        k.type = kind_type_id(k.key, taken);
        ids_.emplace(k.key, k.type);
    }
    k.record = &*records_.insert(kind_record(k, base->record)).first;
    Known& node = known_[k.type];
    node.base = k.base;
    node.record.store(k.record, std::memory_order_release);
    if (!node.type) {
        auto& head = buckets_[k.type % buckets_.size()];
        node.type = k.type;
        node.next = head.load(std::memory_order_relaxed);
        head.store(&node, std::memory_order_release);
    }
    *type = k.type;
    if (had != kinds_.end()) {
        k.on = had->kind.on;  // the player's choice stays
        had->kind = std::move(k);
    } else {
        kinds_.push_back(Entry{std::move(k), next_++});
    }
    publish_locked();
    return KILN_OK;
}

KilnResult Kinds::remove(KilnOwner owner, uint32_t type) {
    std::lock_guard lk(mu_);
    if (!std::erase_if(kinds_, [&](const Entry& e) { return e.kind.owner == owner && e.kind.type == type; }))
        return KILN_ERR_NOT_FOUND;
    publish_locked();
    return KILN_OK;
}

void Kinds::drop(KilnOwner owner) {
    std::lock_guard lk(mu_);
    retired_.insert(owner);
    subscribers_.erase(owner);
    if (std::erase_if(kinds_, [&](const Entry& e) { return e.kind.owner == owner; })) publish_locked();
}

KilnResult Kinds::copy(KilnMarkerKind* out, uint32_t capacity, uint32_t* count) const {
    if (!count || (capacity && (!out || out[0].size < sizeof(KilnMarkerKind)))) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(mu_);
    *count = static_cast<uint32_t>(kinds_.size());
    const uint32_t stride = capacity ? out[0].size : 0;
    for (uint32_t i = 0; i < capacity && i < *count; ++i) {
        const Kind& k = kinds_[i].kind;
        KilnMarkerKind v{};
        v.size = stride;
        v.type = k.type;
        v.base = k.base;
        v.flags = k.flags | (listed_.count(k.type) ? static_cast<uint32_t>(KILN_MARKER_KIND_LISTED) : 0u);
        v.scale = k.scale;
        v.rgba = k.rgba;
        v.category = k.category;
        v.on = k.on;
        std::memcpy(v.image, k.image.data(), 16);
        v.owner = k.owner;
        std::memcpy(v.key, k.key.data(), k.key.size());
        std::memcpy(v.name, k.name.data(), k.name.size());
        std::memcpy(reinterpret_cast<uint8_t*>(out) + static_cast<size_t>(i) * stride, &v, sizeof v);
    }
    return KILN_OK;
}

bool Kinds::switch_locked(Entry& e, bool on, bool by_player) {
    if (e.kind.on == on) return false;
    e.kind.on = on;
    changes_.push_back(Change{e.kind.type, on, by_player});
    changed_.store(true, std::memory_order_release);
    return true;
}

KilnResult Kinds::set_on(uint32_t type, bool on, bool by_player) {
    std::lock_guard lk(mu_);
    for (Entry& e : kinds_)
        if (e.kind.type == type) {
            if (switch_locked(e, on, by_player)) publish_locked();
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}

const TypeRecord* Kinds::lookup(uint32_t type) const {
    const Known* p = buckets_[type % buckets_.size()].load(std::memory_order_acquire);
    for (; p; p = p->next)
        if (p->type == type) return p->record.load(std::memory_order_acquire);
    return nullptr;
}

bool Kinds::can_solo(uint32_t type, bool enabled) const {
    std::lock_guard lk(mu_);
    if (!known_.count(type)) return true;
    return enabled && listed_.count(type) && set_->find(type);
}

void Kinds::solo(uint32_t type) {
    std::lock_guard lk(mu_);
    bool any = false;
    for (Entry& e : kinds_)
        if (listed_.count(e.kind.type)) any |= switch_locked(e, e.kind.type == type, true);
    if (any) publish_locked();
}

void Kinds::all_on() {
    std::lock_guard lk(mu_);
    bool any = false;
    for (Entry& e : kinds_)
        if (listed_.count(e.kind.type)) any |= switch_locked(e, true, true);
    if (any) publish_locked();
}

KilnResult Kinds::subscribe(KilnOwner owner, KilnMarkerKindFilterFn fn, void* user) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(mu_);
    if (retired_.count(owner)) return KILN_ERR_REVOKED;
    if (fn)
        subscribers_[owner] = Subscriber{fn, user};
    else
        subscribers_.erase(owner);
    return KILN_OK;
}

std::shared_ptr<const KindSet> Kinds::get() const {
    std::lock_guard lk(mu_);
    return set_;
}

bool Kinds::has(uint32_t type) const { return any() && get()->find(type) != nullptr; }

uint32_t Kinds::base_of(uint32_t type) const {
    std::lock_guard lk(mu_);
    const auto it = known_.find(type);
    return it != known_.end() ? it->second.base : 0;
}

void Kinds::set_listed(std::vector<uint32_t> types) {
    std::lock_guard lk(mu_);
    listed_ = std::unordered_set<uint32_t>(types.begin(), types.end());
}

void Kinds::deliver() {
    if (!changed_.load(std::memory_order_acquire)) return;
    std::vector<Change> changes;
    std::vector<KilnOwner> owners;
    {
        std::lock_guard lk(mu_);
        changes.swap(changes_);
        changed_.store(false, std::memory_order_relaxed);
        for (const auto& [owner, s] : subscribers_) owners.push_back(owner);
    }
    std::sort(owners.begin(), owners.end());
    for (const Change& c : changes)
        for (const KilnOwner owner : owners) {
            Subscriber s{};
            {
                std::lock_guard lk(mu_);  // an owner that retired since gets no call any more
                const auto it = subscribers_.find(owner);
                if (it == subscribers_.end()) continue;
                s = it->second;
            }
            s.fn(c.type, c.on, c.by_player, s.user);
        }
}

void Kinds::publish_locked() {
    auto s = std::make_shared<KindSet>();
    for (const Entry& e : kinds_) s->kinds.push_back(e.kind);
    std::sort(s->kinds.begin(), s->kinds.end(), [](const Kind& a, const Kind& b) { return a.type < b.type; });
    for (const auto& [type, k] : known_) s->records.emplace_back(type, k.record.load());
    any_.store(!s->kinds.empty(), std::memory_order_relaxed);
    set_ = std::move(s);
    generation_.fetch_add(1, std::memory_order_release);
}

Kinds& marker_kinds() {
    static Kinds* k = new Kinds;
    return *k;
}

// ---- the filter's list ----------------------------------------------------------------------------------------------------

FilterState sync_filter(uint8_t* ui, const FilterLayout& l, const KindSet& set, std::vector<uint32_t>* put, uint32_t* left_out) {
    constexpr uint32_t E = FilterLayout::kEntry;
    *left_out = 0;
    uint8_t* const list = ui + l.list;
    const uint32_t was = ui[l.count];
    if (l.capacity > KILN_MAP_FILTERS || was > l.capacity) return FilterState::Refused;
    std::vector<std::array<uint8_t, E>> rows;
    rows.reserve(l.capacity);
    for (uint32_t i = 0; i < was; ++i) {
        std::array<uint8_t, E> row;
        std::memcpy(row.data(), list + size_t{i} * E, E);
        uint32_t type = 0;
        std::memcpy(&type, row.data(), 4);
        if (std::find(put->begin(), put->end(), type) == put->end() && !set.record(type)) rows.push_back(row);
    }
    put->clear();
    for (const Kind& k : set.kinds) {
        if (!(k.flags & KILN_MARKER_KIND_IN_FILTER)) continue;
        if (rows.size() >= l.capacity) {
            ++*left_out;
            continue;
        }
        std::array<uint8_t, E> row{};
        std::memcpy(row.data(), &k.type, 4);
        const uint8_t category = (*k.record)[TypeField::category];
        row[l.category] = category;
        row[l.on] = k.on;
        const auto at = std::find_if(rows.begin(), rows.end(), [&](const auto& r) { return r[l.category] > category; });
        rows.insert(at, row);
        put->push_back(k.type);
    }
    const size_t bytes = rows.size() * E;
    if (rows.size() == was && (!bytes || std::memcmp(list, rows.data(), bytes) == 0)) return FilterState::Same;
    if (bytes) std::memcpy(list, rows.data(), bytes);
    ui[l.count] = static_cast<uint8_t>(rows.size());
    return FilterState::Changed;
}

// ---- the glue --------------------------------------------------------------------------------------------------------------

#ifndef KILN_MARKERS_KINDS_PURE

namespace {

namespace gf = kiln::gate::functions;

constexpr char kKinds[] = "markers.types";
// kiln-game-value: not a game value: Kiln's link order (what a mod's own hook on the type lookup returns comes last)
constexpr int32_t kKindPriority = -900;
// kiln-game-value: not a game value: Kiln's own bound on a sane offset inside the client's UI play data
constexpr int64_t kUiOffsetMax = int64_t{1} << 28;

FilterLayout g_filter;                // written once by marker_kinds_setup, before g_on
std::atomic<bool> g_on{false};
// the client's main thread from here on
int g_hook = 0;                       // 0 not asked, 1 in, -1 refused
uint64_t g_seen = 0;                  // the generation of g_now
std::shared_ptr<const KindSet> g_now = std::make_shared<KindSet>();
std::vector<uint32_t> g_put;          // the types of ours in the filter's list
uint32_t g_left_out = 0;

KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }
bool constant(const char* name, int64_t* out) { return g.api->constant && g.api->constant(str(name), out) == KILN_OK; }

void off(uint32_t reason, const char* why) {
    g_on = false;
    logf(KILN_LOG_WARN, "markers: %s", why);
    report(kKinds, KILN_CAP_UNAVAILABLE, reason, why);
}

// A few thousand calls a frame while the map is open: the game's answer stands unless it knows no such type. A kind that
// is gone, and every kind after a fault elsewhere, still has its record: a row or a filter entry may name it for a moment.
void on_type_record(gf::markers::typeRecord::AfterEvent& ev) {
    if (ev.result() || !ev.type || ev.unwinding()) return;
    if (const TypeRecord* r = marker_kinds().lookup(ev.type)) ev.set_result(const_cast<uint8_t*>(r->data()));
}

// The player's click on a type in the filter. For a kind the game's own function does not run: its list of hidden types
// is saved with the character.
void on_filter_set(gf::markers::typeFilterSet::OverrideEvent& ev) {
    if (g_on.load(std::memory_order_relaxed) && marker_kinds().set_on(ev.type, ev.hidden == 0, true) == KILN_OK) return;
    if (marker_kinds().base_of(ev.type)) return;  // a kind that went since the filter was drawn
    (void)ev.call_original();
}

void on_filter_solo(gf::markers::typeFilterSolo::OverrideEvent& ev) {
    // The original clears the character's choices before walking the game's own registry.
    const bool enabled = g_on.load(std::memory_order_relaxed);
    if (!marker_kinds().can_solo(ev.type, enabled)) return;
    if (ev.call_original() == KILN_OK && enabled && ev.type) marker_kinds().solo(ev.type);
}

void on_filter_reset(gf::markers::typeFilterReset::AfterEvent& ev) {
    if (!ev.unwinding() && g_on.load(std::memory_order_relaxed)) marker_kinds().all_on();
}

void on_hook_disabled(KilnHandle) {
    if (g_on.exchange(false, std::memory_order_acq_rel))
        off(KILN_CAP_REASON_FAULTED, "a hook of the mods' marker types faulted and was switched off: their markers are drawn as "
                                     "the game's type they are based on (markers.types)");
}

bool hook_in() {
    auto set = gf::markers::typeFilterSet::override_fn(g.owner, &on_filter_set, 0, KILN_GF_SUB_NO_CALLER, "markers/TypeFilterSet",
                                                       &on_hook_disabled);
    auto solo = gf::markers::typeFilterSolo::override_fn(g.owner, &on_filter_solo, 0, KILN_GF_SUB_NO_CALLER, "markers/TypeFilterSolo",
                                                   &on_hook_disabled);
    auto reset = gf::markers::typeFilterReset::after(g.owner, &on_filter_reset, 0, KILN_GF_SUB_NO_CALLER, "markers/TypeFilterReset",
                                                     &on_hook_disabled);
    if (!set.ok() || !solo.ok() || !reset.ok()) return false;
    // the lookup last: the game knows no kind before the filter's clicks are taken
    auto record = gf::markers::typeRecord::after(g.owner, &on_type_record, kKindPriority, KILN_GF_SUB_NO_CALLER, "markers/TypeRecord",
                                                 &on_hook_disabled);
    if (!record.ok()) return false;
    (void)set.detach();
    (void)solo.detach();
    (void)reset.detach();
    (void)record.detach();
    return true;
}

}  // namespace

bool marker_kinds_on() { return g_on.load(std::memory_order_acquire); }
const KindSet& marker_kinds_now() { return *g_now; }
bool marker_kinds_wanted() {
    return g_on.load(std::memory_order_relaxed) && (marker_kinds().any() || !g_now->kinds.empty() || !g_put.empty());
}

void marker_kinds_setup() {
    int64_t list = 0, count = 0, cap = 0, category = 0, on = 0, size = 0, id = 0, rec_category = 0, filterable = 0, custom = 0,
            icon = 0, muted = 0, dot = 0;
    if (!g.client_post)
        return off(KILN_CAP_REASON_SERVICE_MISSING, "the client world's step could not be subscribed: a mod's marker types are "
                                                    "drawn as the game's type they are based on (markers.types)");
    if (!g.api->feature || !g.api->feature(str("qualified/markers.types")) || !gf::markers::typeRecord::is_resolved() ||
        !gf::markers::typeFilterSet::is_resolved() || !gf::markers::typeFilterSolo::is_resolved() ||
        !gf::markers::typeFilterReset::is_resolved() || !constant("markers/filter.list", &list) ||
        !constant("markers/filter.count", &count) || !constant("markers/filter.capacity", &cap) ||
        !constant("markers/filter.category", &category) || !constant("markers/filter.on", &on) ||
        !constant("markers/type.size", &size) || !constant("markers/type.id", &id) ||
        !constant("markers/type.category", &rec_category) || !constant("markers/type.filterable", &filterable) ||
        !constant("markers/type.custom", &custom) || !constant("markers/type.icon", &icon) ||
        !constant("markers/type.muted_icon", &muted) || !constant("markers/type.dot", &dot))
        return off(KILN_CAP_REASON_SYMBOL_MISSING, "a mod's marker types cannot be added on this game build (markers.types): their "
                                                   "markers are drawn as the game's type they are based on");
    const bool record_same = size == static_cast<int64_t>(kTypeRecordSize) && id == static_cast<int64_t>(TypeField::id) &&
                             rec_category == static_cast<int64_t>(TypeField::category) &&
                             filterable == static_cast<int64_t>(TypeField::filterable) &&
                             custom == static_cast<int64_t>(TypeField::custom) && icon == static_cast<int64_t>(TypeField::icon) &&
                             muted == static_cast<int64_t>(TypeField::muted_icon) && dot == static_cast<int64_t>(TypeField::dot);
    if (!record_same || list <= 0 || list > kUiOffsetMax || cap != KILN_MAP_FILTERS || count != list + cap * FilterLayout::kEntry ||
        category < 4 || category >= FilterLayout::kEntry || on < 4 || on >= FilterLayout::kEntry || on == category)
        return off(KILN_CAP_REASON_FAULTED, "the game's marker types or the map filter's list differ from the measured ones: a "
                                            "mod's marker types are drawn as the game's type they are based on (markers.types)");
    g_filter = {list, count, static_cast<uint32_t>(cap), static_cast<uint32_t>(category), static_cast<uint32_t>(on)};
    g_on = true;
    report(kKinds, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
}

bool marker_kinds_step(uint8_t* ui) {
    if (!marker_kinds_wanted() || g_hook < 0) return false;
    bool changed = false;
    if (const uint64_t gen = marker_kinds().generation(); gen != g_seen) {
        g_now = marker_kinds().get();
        g_seen = gen;
        changed = true;
    }
    if (g_hook == 0 && !g_now->kinds.empty()) {
        if (!hook_in()) {
            g_hook = -1;
            off(KILN_CAP_REASON_FAULTED, "the game's marker type lookup or its map filter could not be hooked: a mod's marker "
                                         "types are drawn as the game's type they are based on (markers.types)");
            return true;
        }
        g_hook = 1;
        logf(KILN_LOG_INFO, "markers: the map knows the mods' own marker types (markers.types)");
    }
    uint32_t left_out = 0;
    const FilterState state = sync_filter(ui, g_filter, *g_now, &g_put, &left_out);
    if (state == FilterState::Refused) {
        marker_kinds_fault();
        return true;
    }
    if (changed || state == FilterState::Changed) marker_kinds().set_listed(g_put);
    if (left_out > g_left_out)
        logf(KILN_LOG_WARN, "markers: the map's filter holds %u types of markers: %u of the mods' own are not listed in it (they "
                            "are still drawn)", g_filter.capacity, left_out);
    g_left_out = left_out;
    return changed;
}

void marker_kinds_reset() {
    g_put.clear();
    marker_kinds().set_listed({});
}

void marker_kinds_fault() {
    if (g_on.load(std::memory_order_relaxed))
        off(KILN_CAP_REASON_FAULTED, "the map filter's list did not look as measured: a mod's marker types are drawn as the game's "
                                     "type they are based on until the game restarts (markers.types)");
}

#endif  // KILN_MARKERS_KINDS_PURE

}  // namespace kmk
