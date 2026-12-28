// SPDX-License-Identifier: MIT
// kiln.markers.map v5 (abi/services/kiln_markers_map.h; GitHub issue 453): rules for single markers of the game's own map
// rows. A rule names markers by data (entity, place, type, name id, what the player knows) and says what changes. The
// rules of every owner are one immutable set with an index per condition; game_rows.h's pass asks for each of the game's
// rows once and keeps the answer until that row or the set changes. What the draw needs (picture, colour, opacity, size)
// goes into a table by the row's slot in the list (marker_looks.h): the draw looks it up by the entry's address, without a
// lock, an allocation or a call. After Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT), which retypes, blanks and
// titles single markers. Pure: tests/marker_rules_test.cpp.
#ifndef KILN_MARKERS_MARKER_RULES_H
#define KILN_MARKERS_MARKER_RULES_H
#include <array>
#include <atomic>
#include <cstdint>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_markers_map.h"

namespace kmk {

struct MarkerRule {
    uint32_t match = 0, look = 0;  // KILN_MARKER_MATCH_*, KILN_MARKER_LOOK_*
    int32_t priority = 0;
    uint32_t entity = 0, type = 0, loca = 0, visibility = 0;
    double x = 0, z = 0, radius = 0;
    float opacity = 1, scale = 1;
    uint32_t rgba = 0xffffffffu, icon = 0;
    uint8_t scheme = 0;  // the game's pin colour nearest to rgba (map_list.h)
    std::array<uint8_t, 16> image{};
    const char* title = nullptr;  // MarkerTitles' copy: never moved or freed
    uint32_t title_len = 0;
    uint64_t title_hash = 0;
    KilnOwner owner = 0;
    uint32_t group = 0, index = 0;
    uint64_t order = 0;  // the set's: the newest counts first
};

// What the rules look at in one of the game's rows.
struct MarkerFacts {
    uint32_t entity = 0, type = 0, loca = 0, visibility = 0;  // visibility: KILN_MARKER_GAME_*
    double x = 0, y = 0, z = 0;
    bool operator==(const MarkerFacts&) const = default;
};

// One rule that gives part of a marker's look.
struct MarkerHit {
    uint32_t rule = 0;   // in MarkerRuleSet::rules
    uint32_t gives = 0;  // KILN_MARKER_LOOK_*
};
inline constexpr size_t kMarkerHitsMax = 5;  // the picture, the title, the colour, the fade, the size; or one HIDE

struct MarkerLook {
    uint32_t look = 0;  // 0: the game's own look
    const MarkerRule* picture = nullptr;  // ICON, IMAGE or KEEP_ICON
    const MarkerRule* title = nullptr;
    const MarkerRule* color = nullptr;
    float opacity = 1, scale = 1;
    std::array<MarkerHit, kMarkerHitsMax> hits{};
    uint32_t hit_count = 0;
};

// Every owner's rules in the order they count, with the indexes. Immutable once published.
struct MarkerRuleSet {
    std::vector<MarkerRule> rules;
    uint32_t looks = 0;  // every rule's look bits together
    // Fills `out` (cleared first). scratch: the caller's, so that a row allocates nothing.
    void decide(const MarkerFacts& facts, std::vector<uint32_t>* scratch, MarkerLook* out) const;
    void index();  // after `rules` is filled and sorted

private:
    static bool matches(const MarkerRule& r, const MarkerFacts& f);
    static uint64_t cell_key(int64_t cx, int64_t cz) { return static_cast<uint64_t>(cx) << 32 ^ (static_cast<uint64_t>(cz) & 0xffffffffu); }
    std::unordered_map<uint32_t, std::vector<uint32_t>> by_entity_, by_loca_, by_type_;
    std::unordered_map<uint64_t, std::vector<uint32_t>> by_cell_;
    std::vector<uint32_t> others_;  // a wide place or only a visibility: tried for every row
};

// Titles for the game's list entries: one copy of each text for the life of the process, since the game's map keeps a
// pointer to it past the step that wrote it. A new text beyond the budget is refused (the rule keeps its other changes).
class MarkerTitles {
public:
    // kiln-game-value: not a game value: Kiln's own budget of titles, about 30,000 different ones
    static constexpr size_t kBytes = size_t{4} << 20;
    bool intern(std::string_view text, const char** p, uint64_t* hash);

private:
    std::mutex mu_;
    std::deque<std::string> texts_;  // a deque never moves its elements
    std::unordered_map<std::string_view, uint64_t> index_;
    size_t used_ = 0;
};

// The rules' argument check (set_marker_rules' INVALID_ARGUMENT and NOT_FOUND). known(type): the icon catalog or the
// kinds have it (null: no catalog loaded, any type is taken).
KilnResult check_marker_rules(const KilnMarkerRule* rules, uint32_t n, bool (*known)(uint32_t, void*), void* user);

class MarkerRules {
public:
    // Checked before. n 0 drops the group. *untitled: titles left out because the budget is used up.
    KilnResult set(KilnOwner owner, uint32_t group, const KilnMarkerRule* rules, uint32_t n, MarkerTitles* titles,
                   uint32_t* untitled);
    void drop(KilnOwner owner);  // retires the owner under set's lock: no later set of its stays
    // The client world ended: the groups with an ENTITY rule go (the ids can be used again), the others stay.
    void clear_world();
    uint64_t order(KilnOwner owner, uint32_t group) const;  // the group's set, a new number for each; 0: none
    std::shared_ptr<const MarkerRuleSet> get() const;
    // One load, for the step: moves with every published set.
    uint64_t generation() const { return generation_.load(std::memory_order_acquire); }
    bool any() const { return any_.load(std::memory_order_relaxed); }

private:
    struct Owned {
        KilnOwner owner;
        uint32_t group;
        uint64_t order;
        std::vector<MarkerRule> rules;
    };
    void publish_locked();
    mutable std::mutex mu_;
    std::vector<Owned> owned_;
    std::unordered_set<KilnOwner> retired_;
    uint64_t next_ = 1;
    std::shared_ptr<const MarkerRuleSet> set_ = std::make_shared<MarkerRuleSet>();
    std::atomic<uint64_t> generation_{0};
    std::atomic<uint64_t> world_{0};
    std::atomic<bool> any_{false};
};

// The step's side: one answer per row of the game's, kept while the row's facts and the set are the same. All on the
// client world's thread.
class MarkerRulePass {
public:
    void use(std::shared_ptr<const MarkerRuleSet> set);  // another set forgets every answer
    bool active() const { return set_ && !set_->rules.empty(); }
    void begin(size_t rows);                      // a pass over that many of the game's rows starts
    const MarkerLook* decide(size_t row, const MarkerFacts& facts);  // null: the game's own look
    void place(size_t slot, size_t row);          // the row went to that slot of the list
    // By slot: the look of each kept row, null for the game's own. Valid until the next begin or use.
    const std::vector<const MarkerLook*>& slots() const { return slots_; }
    // The hits of the last pass, marker by marker, for the read.
    void collect(std::vector<KilnMarkerRuleHit>* out) const;
    const MarkerRuleSet* set() const { return set_.get(); }
    uint64_t decided() const { return decided_; }  // rows matched against the rules since the start (the tests)
    void clear();

private:
    struct Row {
        MarkerFacts facts;
        MarkerLook look;
        bool known = false;
        bool visited = false;
    };
    std::shared_ptr<const MarkerRuleSet> set_;
    std::vector<Row> rows_;
    std::vector<const MarkerLook*> slots_;
    std::vector<uint32_t> scratch_;
    size_t count_ = 0;
    uint64_t decided_ = 0;
};

// Whose map reads list the markers this character has not found.
class HiddenWatch {
public:
    KilnResult set(KilnOwner owner, bool on);
    void drop(KilnOwner owner);
    bool any() const { return any_.load(std::memory_order_relaxed); }

private:
    std::mutex mu_;
    std::unordered_set<KilnOwner> owners_, retired_;
    std::atomic<bool> any_{false};
};

// The last pass's hits for marker_rule_hits (any thread).
class MarkerHitsSnapshot {
public:
    void publish(std::vector<KilnMarkerRuleHit> hits, uint64_t step);
    void clear();
    KilnResult copy(KilnMarkerRuleHit* hits, uint32_t capacity, uint32_t* count, uint64_t* step) const;

private:
    mutable std::mutex mu_;
    std::vector<KilnMarkerRuleHit> hits_;
    uint64_t step_ = 0;
};

MarkerRules& marker_rules();           // the process's (never destroyed), as the four below
MarkerTitles& marker_titles();
HiddenWatch& hidden_watch();
MarkerHitsSnapshot& marker_hits();

}  // namespace kmk
#endif
