// SPDX-License-Identifier: MIT
// kiln.markers.map v2 (abi/services/kiln_markers_map.h; lane gel-native-map, guided by Worst Map, GreeneyeDS,
// worst-map-mod-enshrouded, MIT): rules on the game's own rows of the map's normal list, applied after each client step
// before kiln.markers' own rows go in. Pure: the glue (surfaces.cpp) calls it under a fault guard on the game's list; the
// host test (tests/game_rows_test.cpp) on plain memory.
#ifndef KILN_MARKERS_GAME_ROWS_H
#define KILN_MARKERS_GAME_ROWS_H
#include <array>
#include <string>
#include <cstdint>
#include <unordered_set>
#include <memory>
#include <mutex>
#include <vector>

#include "kiln_api.h"
#include "map_list.h"
#include "marker_rules.h"
#include "services/kiln_markers_map.h"

namespace kmk {

struct GameRule {
    uint32_t type = 0;
    uint32_t action = 0;  // KILN_MARKER_GAME_*
    uint32_t value = 0;   // RETYPE: the type; SHOW: the visibility
};

// The rules in force: for each type the newest rule of every owner, sorted by type (binary search).
struct RuleSet {
    std::vector<GameRule> rules;
    bool show = false;    // a SHOW rule is in force (the hidden markers are wanted)
    bool retype = false;  // a RETYPE rule is in force (applying twice would chain: the glue skips an unchanged list)
    const GameRule* find(uint32_t type) const;
};

// Checks one owner's rules (KilnMarkersMapApi.set_game_rules' INVALID_ARGUMENT and NOT_FOUND). known(type): the loaded
// icon catalog has it (null: no catalog loaded, any RETYPE target is taken).
KilnResult check_game_rules(const KilnMarkerGameRule* rules, uint32_t n, bool (*known)(uint32_t, void*), void* user);

// Every owner's rules; set and drop on any thread, the step reads an immutable snapshot.
class GameRules {
public:
    KilnResult set(KilnOwner owner, const KilnMarkerGameRule* rules, uint32_t n); // checked before; n 0 clears
    void drop(KilnOwner owner); // marks retired and drops under the same mutex as set; no late setter can reinstall

    std::shared_ptr<const RuleSet> get() const;
    void clear();

private:
    struct Owned {
        KilnOwner owner;
        uint64_t order;  // set's order: the newest wins per type
        std::vector<GameRule> rules;
    };
    void publish_locked();
    mutable std::mutex mu_;
    std::vector<Owned> owned_;
    std::unordered_set<KilnOwner> retired_; // same lock: mark/drop and check/set are atomic, with no second lock order
    uint64_t next_ = 1;
    std::shared_ptr<const RuleSet> set_ = std::make_shared<RuleSet>();
};

// One game row as the game wrote it and what the rules did (KilnMarkerGameRow).
struct GameRowInfo {
    uint32_t type, shown_type, visibility, flags, loca_id;
    double x, y, z;
    uint32_t entity = 0, name_loca = 0;
    bool identity_known = false;
    std::string display_name;
};

// Public visibility ordinals are Kiln's protocol, never game bytes. The glue fills this table from the running
// build's qualified markers/visibility.* constants; an unresolved/duplicate table or an unknown game byte refuses.
struct GameVisibility {
    std::array<uint8_t, 4> bytes{};
    bool valid() const;
    bool from_game(uint8_t byte, uint32_t* value) const;
    uint8_t to_game(uint32_t value) const { return bytes[value]; } // public value checked by check_game_rules
};
inline constexpr uint64_t kGameRowsRefused = UINT64_MAX; // Kiln's sentinel, never a game list count

// The list's entries [0, game) are the game's, [game, total) kiln.markers' own (moved down with the kept rows). Applies
// `rules` to the game's rows: HIDE and a hidden row (visibility Hidden) no SHOW rule keeps are taken out, SHOW's rows
// get its visibility, RETYPE's their new type; the kept rows are compacted in their order. `tag`: the entry's loca id
// offset (markers/entry.tag). info (optional): one GameRowInfo per game row. Returns the new total; *kept the game's
// rows left. kGameRowsRefused: unknown/unresolved visibility; nothing is written (all inputs are preflighted).
// marks (optional, since v5): the rules for single markers, asked after the type rules for each row those keep, with the
// type and visibility the game wrote. A HIDE takes the row out, a title goes into the entry's text view (a layout with a
// label), a colour's nearest scheme into its colour byte (a layout with a colour); the rest is the draw's, which finds it
// by the slot the row went to (MarkerRulePass::slots).
uint64_t apply_game_rules(uint8_t* data, uint64_t game, uint64_t total, const MapLayout& l, uint32_t tag,
                          const RuleSet& rules, const GameVisibility& visibility, uint64_t* kept,
                          std::vector<GameRowInfo>* info, MarkerRulePass* marks = nullptr);

// The glue's bounded per-world pass. Remembers original rows only while the list still holds exactly its previous
// output (the game did not refill it), so retypes never chain and changing/clearing rules restores the game rows.
// changed names a presentation change (type/visibility/identity/order), not the game's per-frame UID or position:
// the map caches these looks, but reads positions live. clear() on a new world or UI object drops every copied row.
class GameRowPass {
public:
    uint64_t apply(uint8_t* data, uint64_t game, uint64_t total, const MapLayout& layout, uint32_t tag,
                   const RuleSet& rules, const GameVisibility& visibility, uint64_t* kept, bool* changed,
                   MarkerRulePass* marks = nullptr);
    const std::vector<GameRowInfo>& info() const { return info_; }
    void clear();
private:
    struct Look {
        uint32_t type, visibility, loca;
        uint64_t title = 0;  // the hash of the text a rule gave it: the map keeps the names it resolved
        bool operator==(const Look&) const = default;
    };
    std::vector<uint8_t> source_, after_;
    std::vector<Look> looks_;
    std::vector<GameRowInfo> info_;
    bool have_after_ = false;
};

// Display-name priority for the detailed snapshot: localized text, catalog alias made readable, derived type name.
std::string game_row_display_name(uint32_t type, std::string_view localized, std::string_view alias);

// The snapshot game_rows() copies out (any thread).
class GameRowsSnapshot {
public:
    void publish(std::vector<GameRowInfo> rows, uint64_t step);
    void clear();
    KilnResult copy(KilnMarkerGameRow* rows, uint32_t capacity, uint32_t* count, uint64_t* step) const;
    KilnResult copy_detail(KilnMarkerGameRowDetail* rows, uint32_t capacity, uint32_t* count, uint64_t* step) const;

private:
    struct List {
        std::vector<GameRowInfo> rows;
        uint64_t step = 0;
    };
    mutable std::mutex mu_;
    std::shared_ptr<const List> list_;
};

GameRules& game_rules();           // the process's (never destroyed)
GameRowsSnapshot& game_snapshot();  // the process's (never destroyed)

}  // namespace kmk
#endif
