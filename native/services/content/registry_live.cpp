// SPDX-License-Identifier: MIT
// gate: binder definitions (kiln.content's live back-end: the Gate's LAYERED definitions kinds, both bands of the flip)
// kiln.content: the registry's live back-end (registry P1 slice S9). What it does and why: registry_live.h.
#include "registry_live.h"
#include "registry_entries.h"
#include "drop_walk.h"
#include "fog_live.h"  // live fog: game:fog's render route (fog_live.cpp on the client)
#include "registry/declared.h"
#include "registry/game_texts.h"
#include "registry/saves.h"
#include "resource_read.h"  // gd::note_moved_list: the lists the layers below move into near memory
#include "services/kiln_caps.h"

#include <algorithm>
#include <atomic>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <deque>
#include <iterator>
#include <optional>
#include <string_view>
#include <system_error>
#include <thread>
#include <tuple>
#include <type_traits>
#include <unordered_map>
#include <unordered_set>

#include "../../core/src/gate_internal.h"
#include "../items/toolwear_internal.h"  // G11b: items.toolWear's back-end (kiln.internal.toolwear, lane G10)
#include "../items/basestock_logic.h"   // cstock-live step 2: storage.craftingStock after the start (kiln.internal.basestock)
#include "../combat/actionspeed_internal.h"  // attr-gear: items.attackSpeed's back-end (kiln.internal.actionspeed)
#include "../combat/modbonus_internal.h"     // lane modattr-equip: a mod attribute's bonus on an item (kiln.internal.modbonus)
#include "registry/buff_ref.h"
#include "registry/drift.h"
#include "registry/live_conv.h"
#include "registry/live_table.h"
#include "registry/formulas.h"
#include "registry/stage.h"
#include "registry/unmapped.h"
#include "services/kiln_gamedata.h"
#include "services/kiln_registry_live.h"
#include "services/kiln_toolwear.h"
#include "services/kiln_world_relevance.h"  // dev.33.37: creatures.visibilityRange's back-end (kiln.world.relevance)
#include "services/kiln_fishing.h"          // 1.0: fishing.catchCountFactor's back-end (kiln.fishing)
#include "registry/gear_rows.g.h"  // attr-gear R1/R2: the tooltip row of each equipment config (a raw map key's added row)

namespace kc {

uint32_t (*g_registry_type_size)(const char* qname) = &type_size;
int64_t (*g_registry_field_offset)(const char* qname, const char* field) = &field_offset;
uint64_t steady_ms() {
    return static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
}
uint64_t (*g_registry_now_ms)() = &steady_ms;
bool (*g_registry_stack_guard)(std::string* why) = [](std::string* why) { return guard_set(true, why); };
bool (*g_registry_level_guard)(std::string* why) = [](std::string* why) { return level_guard_set(true, why); };
const FogLiveHooks* g_fog_live = nullptr;  // fog_live.cpp installs it in the content service

namespace {

using registry::ChainRow;
using registry::FieldSpec;
using registry::FieldType;
using registry::Value;
namespace rmap = registry::map;
constexpr char kNotExact[] = KILN_REGISTRY_LIVE_REASON_NOT_EXACT ": ";
bool not_exact_reason(const std::string& reason) { return reason.rfind(kNotExact, 0) == 0; }

using SlotBytes = std::array<uint8_t, kSlotBytes>;
struct LiveSlot {
    uintptr_t addr;
    uint8_t size;
};
// One bound slot as the last report saw it (the later-writes look, late_check): its game bytes and store layers, as one number.
struct LateSlot {
    uintptr_t addr;
    uint8_t size;
    uint64_t sig;
};
struct LiveField {
    FieldSpec spec;
    std::vector<LiveSlot> slots;
    std::function<std::optional<Value>(const std::vector<SlotBytes>&, std::vector<double>*)> decode;
    // review-abil: a timing.<kind> moment whose every event a list edit sets waits: no slot, no layer, never refused. Its read is
    // null with this reason; the report names the list edits' writers (by) over the moment's (of). It applies again at the next
    // binding once a claim ends.
    std::string waiting, waiting_by, waiting_of;
};

// attr-gear: an item field's tooltip row (regmap "row", "format", "signed", "rowBase"; a raw map key's from gear_rows.g.h): written
// where the item has the row, added where it has none (add), else only followed. loca 0: none.
struct RowSpec {
    uint32_t loca = 0;
    uint8_t format = 0;      // the row's number format (an added row's valueFormat)
    bool is_signed = true;   // an added row's isSigned
    double scale = 1;        // the row shows the value divided by it (gear_rows.g.h: Movement_Sprint's m/s over a base of 8)
    double base = 0;         // > 0: the row shows round((v / base - 1) x 100) (arrowSpeed: the share above 75 m/s)
    uint8_t shown = 0xff;    // how a value becomes the row's number: 0xff by `format`, else by this format (a cell's own number: 0)
    bool add = true;         // false: the row only follows where the item has it (a field one value with the row's field)
};
// The number a row shows for value v (gd_ui_scale: Percentage x100, Duration s -> ms, ...), clamped to the row's 32 bits.
bool row_number(const RowSpec& r, double v, int32_t* out) {
    int64_t n = 0;
    if (!std::isfinite(v)) return false;
    if (r.base > 0) n = std::llround((v / r.base - 1) * 100);
    else if (!gd_ui_scale(r.shown == 0xff ? r.format : r.shown, v / (r.scale != 0 ? r.scale : 1), &n)) return false;
    *out = static_cast<int32_t>(std::clamp<int64_t>(n, INT32_MIN, INT32_MAX));
    return true;
}
// A row's number back as the value it shows (the inverse of row_number by the row's format; a tooltipRow field's read)
double row_value(const RowSpec& r, int32_t n) {
    if (r.base > 0) return (n / 100.0 + 1) * r.base;
    const uint8_t f = r.shown == 0xff ? r.format : r.shown;
    const double d = f == 1 || f == 4 ? n / 100.0 : f == 2 ? n / 1000.0 : n;
    return d * (r.scale != 0 ? r.scale : 1);
}

struct LiveState {
    std::shared_ptr<RegistryLive> in;
    std::map<std::string, uint64_t> hashes;  // rel -> section hash, last application
    std::map<std::string, std::pair<std::string, std::string>> section_of;  // rel -> (mod, source), last application
    bool applied = false;                     // a first application happened since the install
    bool recomposed = false;                  // a pack reload has recomposed g.in->mods since install
    std::set<std::string> start_raw;          // "<registry>#raw:<key>" present at install (for reload checks)
    std::unordered_map<std::string, std::string> kiln_of;  // "<registry>|<32-bit id>" -> Kiln id (from nums)
    std::unordered_map<std::string, std::string> kiln_by_guid;  // "<registry>|<guid, lower case>" -> Kiln id (from ids)
    std::vector<registry::Refusal> refused;        // this application's live refusals
    std::set<std::string> refused_keys;
    // "<registry>" -> unlogged "read": "never" field paths (empty when the map has none or all were logged).
    std::unordered_map<std::string, std::unordered_set<std::string>> not_read_pending;
    struct Pending {
        registry::FieldRef field;
        std::string guid;
    };
    struct PendingTables {
        std::unordered_map<std::string, std::vector<registry::FieldRef>> by_guid;  // lowercase GUID -> pending fields
        std::set<registry::FieldRef> fields;                                      // O(log N) membership check
        void add(const registry::FieldRef& field, const std::string& guid) {
            if (fields.insert(field).second) by_guid[lower(guid)].push_back(field);
        }
        void clear() { by_guid.clear(), fields.clear(); }
        bool empty() const { return fields.empty(); }
        bool contains(const registry::FieldRef& field) const { return fields.count(field) != 0; }
        std::vector<registry::FieldRef> take(const std::string& guid) {
            std::vector<registry::FieldRef> out;
            if (const auto it = by_guid.find(lower(guid)); it != by_guid.end()) {
                out = std::move(it->second);
                by_guid.erase(it);
                for (const auto& f : out) fields.erase(f);
            }
            return out;
        }
    };
    PendingTables pending_tables;  // drop-table fields whose table the world has not loaded yet
    // drop tables bound: the fields and the stack slots their layers are on, by the table's GUID (lower case), so a table
    // newcontent repoints (selector stacks copied to near memory) is bound again over the stacks the game reads now
    std::map<std::string, std::vector<registry::FieldRef>> table_fields;
    std::map<std::string, std::vector<uintptr_t>> table_addrs;
    // G6b (drop-stack add): tables (GUID, lower case) whose appended stacks kiln.content makes again at the next publish (made as the
    // registry appends them now, or taken off), and the tables a binding appended to (put_all: one no binding appends to any more
    // gets its appended stacks taken off)
    std::set<std::string> drop_refresh, drop_appended;
    // G6b (skills.links): this pass's links taken away (link ids), the ids each list header loses and the headers with a layer
    // (put_all starts them over), and each header's last copy (near memory is never freed: the same list gives the same memory)
    std::set<uint32_t> link_removed;
    std::map<uintptr_t, std::set<uint32_t>> link_drops;
    std::set<uintptr_t> link_layered;
    struct LinkCopy {
        bool have = false;
        uint8_t below[8] = {}, hb[8] = {};
        std::vector<uint32_t> kept;
    };
    std::map<uintptr_t, LinkCopy> link_copies;
    // attr-gear R1: what this pass adds to items that lack a config or a tooltip row, per list header and band (put_all starts them
    // over). Each such header has one layer per band (put by its first binding of the pass) that puts them after the list below, in
    // a stable order (named fields by name, then raw map keys by id). A list with adds is a copy in near memory, by what it holds
    // (the same list below and the same adds give the same memory, never freed); a row's number in it follows its value's slot.
    // An add's value check: the value slot's own evaluation over the value below its band; an element (and its row) whose value
    // the registry refuses (not_exact, its range, its storage) is not put in the list, so the game never takes it with no value
    struct ValueCheck {
        std::shared_ptr<const LayerEval> ev;
        uintptr_t addr = 0;
        uint8_t n = 0, band = 0;
        bool ok() const;
    };
    struct CfgAdd {
        std::string order;
        uintptr_t element = 0;
        uint32_t hash = 0, size = 0;
        ValueCheck check;
    };
    struct RowAdd {
        std::string order;
        RowSpec spec;
        uintptr_t value = 0;  // the slot of the value the row shows (the config's, or a tooltipRow field's own cell)
        Field vf;
        ValueCheck check;
    };
    std::map<std::pair<uintptr_t, uint8_t>, std::vector<CfgAdd>> cfg_adds;
    std::map<std::pair<uintptr_t, uint8_t>, std::vector<RowAdd>> row_adds;
    std::set<std::pair<uintptr_t, uint8_t>> add_layered;  // headers with this pass's layer
    std::map<uintptr_t, GdItemRows> row_lists;            // a list of rows' layout, by its header
    static constexpr size_t kMaxListCopiesPerHeader = 4;
    std::map<std::pair<uintptr_t, uint8_t>, std::deque<std::pair<std::vector<uint8_t>, std::array<uint8_t, 8>>>> list_copies;
    std::map<std::pair<uintptr_t, uint32_t>, uintptr_t> row_cells;  // (rows header, loca id) -> a tooltipRow's own cell (int32)
    std::map<registry::FieldRef, LiveField> fields;  // bound world fields and their report readers
    bool tables_changed = false;
    uint64_t tables_changed_at = 0;  // timestamp when tables_changed last became true
    uint32_t tables_changed_count = 0;  // coalesced drop-table rebinds waiting for registry_live_publish
    bool defer_table_bind = false;  // scoped inside drops_table_loaded: avoids redundant registry_live_table calls
    bool bg_report_dirty = false;
    bool bg_report_immediate = false;
    bool bg_report_running = false;
    uint64_t bg_report_first_at = 0;
    uint64_t bg_report_last_at = 0;
    uint64_t bg_report_token = 0;
    uint32_t bg_report_triggers = 0;  // ReportTrigger bitmask for the pending off-tick refresh
    uint32_t bg_report_tables = 0;    // coalesced drop-table rebinds in the pending off-tick refresh
    std::string late_trigger_field;   // bound field name (from slot_places) that last triggered late_check
    std::map<uint32_t, uint32_t> report_trigger_logged;  // per-trigger-mask log count in this world (caps INFO spam)
    std::shared_ptr<const registry::Result> pending;  // the last application's report, waiting for registry_live_publish
    bool pending_set = false;
    bool pending_application = false;
    bool pending_change = false;
    size_t skipped_logged = 0;  // store_skipped rows already in kiln.log
    // P32: the Kiln place ("items[game:x].maxStack") of every slot a bound field had since the install, so a skipped
    // write or revert is named in Kiln words even after its field was unbound (a removed pack, an ended world)
    std::unordered_map<uintptr_t, std::string> slot_places;
    std::vector<std::string> suspects;  // the drift probe's suspects in this world (drift.h), read at world begin
    // sfi R3: kiln.assets' run-time write records (RegistryLive::runtime_writes), asked at most once per report, only when a
    // row needs a name; dropped when the report is built
    bool runtime_asked = false;
    registry::RuntimeWrites runtime;
    std::set<registry::EntryRef> boot_written;  // entries an old boot document wrote (RegistryLive::old's OldPatch rows), per report
    // Writes made after the last report (registry-followups 1): what that report saw, so registry_live_publish can tell, cheaply
    // and never per tick, when a bound field's slot changed since (late_check): the store's generation, a signature of each
    // bound slot (the game's bytes there and its store layers), when it last looked and how long the next look waits. A look
    // goes over late_slots a batch a tick (late_next: the next one; late_slots.size(): no look going on).
    uint64_t late_gen = 0, late_at = 0, late_wait = 0;
    std::vector<LateSlot> late_slots;
    size_t late_next = 0;
    size_t late_rebuilds = 0;  // in this install (kiln.log names the first one, the others go to the debug log)
    std::map<KilnOwner, std::string> owner_names;  // the core's id of an owner a code writer's row names (name_code_writer)
    std::shared_ptr<const registry::Result> reported;
    bool have_report = false;
    uint32_t ordinal = 0;
    KilnOwner owner = 0;
    struct Change {
        KilnOwner owner = 0;
        std::string mod;
        uint32_t point = 0;
        uint64_t world = 0, order = 0;
        size_t bytes = 0;
        std::vector<registry::Batch> batches;
        std::vector<registry::Refusal> refused;
        bool restart = false, entry_restart = false;
        // Rejected at an application of this world (binding, evaluation or write failure): not composed until the world
        // changes; the handle stays valid and a process change is tried again in the next world (review4 NS2).
        bool inactive = false;
        uint64_t inactive_world = 0;
        // review4 NS6: an entry-point change (MOD_LOAD, WORLD_LOAD, HOT_RELOAD) refuses per entry. Entries refused at
        // binding or evaluation in this world are left out of its composition until the world changes, with their rows.
        std::map<std::pair<std::string, uint32_t>, std::set<std::string>> world_except;  // (source, n) -> Kiln ids
        std::vector<registry::Refusal> world_rows;
        uint64_t except_world = 0;
        // dev.32 (Registry.Reauthor's one turn, registry_live_replace): a retained change the turn takes out, set aside while
        // the turn's candidates compose and write; erased when the turn holds, back in its place when it rolls back.
        bool aside = false;
        bool fog_expired = false;  // a draft or retained WorldLoad handle can outlive its client on a host
    };
    std::map<uint64_t, Change> changes;
    std::set<KilnOwner> dead;
    uint64_t world = 0, next_order = 0;
    uint64_t front_end_gen = 0;  // last front-end mutation counter checked for late adoption
    bool adopt_due = false;      // the world's adoption waits for its data packs (registry_live_world_begin, packs_follow)
    uint32_t world_kind = KILN_WORLD_KINDS;
    // shared, never changed in place: a turn prepared off the world thread composes over the one it took (dev.32)
    std::shared_ptr<const registry::Result> stage_result = std::make_shared<const registry::Result>();
    std::map<registry::EntryRef, registry::EntryDefinition> entry_catalog;
    std::map<registry::EntryRef, std::string> entry_failures, removal_failures;
    std::shared_ptr<const registry::PreparedBase> prepared;
    bool reading = false;
    std::string read_reason;
    bool read_absent = false;  // the read's entry has none of the field (a creature without the component, a perk without a value)
    std::map<registry::FieldRef, LiveField> read_fields;
    std::string read_exclude;                    // a pass read: the reading mod, whose rows it leaves out (attr-gear R1: an added config)
    bool read_capture = false;                   // a pass read: put() keeps each slot's evaluation (review4 NS5)
    std::map<uintptr_t, LayerEval> read_evals;
    std::map<uintptr_t, LayerEval> read_stack_evals;  // the same for the stack band (generation-1 rows, the Gate)
    const Entry* initializing_entry = nullptr; // unpublished, private clone; store_mutex protects this scoped override
    const Schema* initializing_schema = nullptr;
    const registry::json* initializing_values = nullptr;  // all requested first values, before any scalar is written
    registry::EntryRef initializing_ref;
    std::map<uintptr_t, std::pair<uint8_t, LayerEval>> initialize_evals;
    // dev.32 LOOT-2: a turn prepared off the world thread (registry_live_prepare) binds and evaluates into its own containers.
    // While `planning` is set (store_mutex held, one slice of the preparation at a time) a bind writes these instead of the
    // live state, and puts no layer in the store: the turn puts them when it lands (registry_live_install_turn).
    struct Planning {
        std::map<registry::FieldRef, LiveField> fields;
        PendingTables pending_tables;
        std::map<std::string, std::vector<registry::FieldRef>> table_fields;
        std::map<std::string, std::vector<uintptr_t>> table_addrs;
        std::vector<registry::Refusal> refused;
        std::set<std::string> refused_keys;
        struct Put {
            uintptr_t addr = 0;
            uint32_t kind = 0, id = 0;
            int32_t field = -1, sub = -1;
            uint8_t n = 0;
            std::shared_ptr<const LayerEval> eval;
            std::string source, mod;
            bool gate = false;   // store_set_gate once put (an optional enum's switch)
            uint8_t band = 0;    // the Gate: 0 the registry band (generation-0 rows), 1 the stack band (generation-1 rows)
            bool ok = false;     // evaluated: `want` over `below` (the value under the layer's band when it was evaluated)
            SlotBytes below{}, want{};
        };
        std::vector<Put> puts;
        bool guard = false;      // an evaluation would switch a save guard on (a lowered maximum): the turn lands the classic way
        bool dependent = false;  // an evaluation reads other slots' values (a formula's inputs, a tooltip's value): the same
        bool drop_appends = false;  // G6b: a drop table's appended stacks are still to be made by kiln.content: the same
    };
    Planning* planning = nullptr;
    // dev.32 LOOT-2: what a prepared turn is checked against when it lands: `epoch` moves with every composition (what a pass
    // reads), `bind_epoch` with every binding of the live fields (what the turn's bindings take the place of).
    uint64_t epoch = 1, bind_epoch = 1;
    // A landed turn's registry.json report is built off the world thread (registry_live_build_report); until then the world
    // tick's later-writes look waits, and a report still owed after kReportOwedMs is built by the tick's publish.
    bool report_owed = false;
    bool change_report_immediate = false;
    uint64_t report_owed_at = 0;
    uint64_t report_seq = 0, pending_seq = 0;  // reports in the order they were built: an older one never replaces a newer one
    // Effect replay's stand-ins (J3c; content.h kStandInSeq, registry/replay.h): a replayed package's recorded values are put at
    // each world's begin, before the packs, as plain store layers below every pack (one owner per package), evaluated once over
    // the game's originals; the registry's own layers leave their rows out (they lie in the value below). A package is put whole
    // or not at all: while standin_mode is on (one package at a time) a refusal of any of its fields (its saves check, a field
    // this world lacks, a value that does not convert) is standin_fail, and the package's layers come off (standin_out says why).
    bool standin_mode = false;
    std::string standin_mod, standin_fail;
    uint32_t standin_ordinal = 0;
    std::map<std::string, KilnOwner> standin_owners;           // stand-in mod id -> its owner (kept for the process)
    std::map<registry::FieldRef, LiveField> standin_fields;     // their fields' report readers (a field no registry row binds too)
    std::map<std::string, std::string> standin_out;            // this world: a package taken out whole, and why
    std::vector<std::pair<std::string, Pending>> standin_tables;  // (stand-in mod, field) of a drop table not loaded yet
    // review-j3c: a drop table loaded later that refuses a package whose other values this world already holds: taking those off is
    // judged as a write (withdrawal_safe); where it would lower what saves hold without the stack guard, the package stays and only
    // that table is not replayed (standin_partial: why, per package; standin_kept_out: those fields). standin_put: the slots the
    // put_package call now running put (that table's, taken back off)
    std::vector<uintptr_t> standin_put;
    std::map<std::string, std::string> standin_partial;
    std::set<std::pair<std::string, registry::FieldRef>> standin_kept_out;
};
LiveState g;  // under store_mutex
bool inactive_now(const LiveState::Change& c) { return c.aside || (c.inactive && c.inactive_world == g.world); }
// Entry points refuse per entry like GameStart; a MANUAL transaction is all-or-nothing for binding and evaluation (review4 NS6).
bool per_entry(const LiveState::Change& c) { return c.point != KILN_REGISTRY_LIVE_MANUAL; }
uint64_t g_next_change = 0, g_next_world = 0; // never reused, including after an install
std::mutex g_retiring_mu;
std::set<KilnOwner> g_retiring;
thread_local bool g_transaction_active = false;
struct TransactionScope {
    // review-gate-writes: a Gate mod's Content writes waiting on this thread (codefront::defer) land before the transaction, as
    // each was its own turn before it; their turn inside it is refused (UNAVAILABLE), every write would end in the code band
    TransactionScope() { store_settle_now(); g_transaction_active = true; }
    ~TransactionScope() { g_transaction_active = false; }
};
// All callers hold store_mutex, so the token, kind and admission decision are one snapshot.
bool on_live_thread() {
    return !g.world || (g.in && g.in->on_world_thread && g.in->on_world_thread(g.world_kind));
}
// All callers hold store_mutex; the leaf lock covers only incoming retirement notifications.
bool retired(KilnOwner owner) {
    std::lock_guard lock(g_retiring_mu);
    return g.dead.count(owner) || g_retiring.count(owner);
}
auto& fields_target() { return g.standin_mode ? g.standin_fields : g.reading ? g.read_fields : g.planning ? g.planning->fields : g.fields; }

uint32_t kind_of(const std::string& registry) {
    if (registry == "items") return KILN_CONTENT_ITEMS;
    if (registry == "recipes") return KILN_CONTENT_RECIPES;
    if (registry == "loot") return KILN_CONTENT_LOOT;
    if (registry == "drops") return KILN_CONTENT_DROPS;
    if (registry == "lootRules") return KILN_CONTENT_LOOT_RULES;
    if (registry == "randomLoot") return KILN_CONTENT_RANDOM_LOOT;
    return 0;
}

// dev.32: registries whose entries are kiln.gamedata's (creatures: the templates; arsenals; perks; skills: the skill tree's
// nodes and buffs: the buff collection's records, both by their 32-bit id; abilities: sequence resources): bound through gamedata's value slots (gd_value_slot), their store kind GD_KIND_BASE + the section,
// so a data pack's section layers lie below the registry's and the content sync sends the registry's. 0: not one of them.
uint32_t gd_section_of(const std::string& registry) {
    if (registry == "creatures") return KILN_GD_TEMPLATES;
    if (registry == "impacts") return KILN_GD_TEMPLATES;  // dev.32 round 2: the templates that run an impact program
    if (registry == "arsenals") return KILN_GD_ARSENALS;
    if (registry == "perks") return KILN_GD_PERKS;
    if (registry == "skills") return KILN_GD_SKILLS;
    if (registry == "buffs") return KILN_GD_BUFFS;
    if (registry == "abilities") return KILN_GD_SEQUENCES;  // a sequence resource (its first part is the section's entry)
    if (registry == "storage") return KILN_GD_TEMPLATES;    // dev.32 R3c: a container's template (areaDeposit)
    if (registry == "spawns") return KILN_GD_TEMPLATES;     // round 3 (the Gate, G11): a natural spawner's template (RandomSpawner)
    if (registry == "movement") return KILN_GD_TEMPLATES;   // 0.2.0-dev.32.1: a player template (step heights, fall damage, discovery range)
    if (registry == "balance") return KILN_GD_BALANCE;      // the world's resident BalancingTable, never an asset override
    if (registry == "fishing") return KILN_GD_TEMPLATES;    // 1.0: a catch's or spot's template (spawn tables: the start only)
    return 0;
}
const char* entry_word(const std::string& registry) {
    if (registry == "creatures") return "creature";
    if (registry == "impacts") return "impact";
    if (registry == "arsenals") return "arsenal";
    if (registry == "perks") return "perk";
    if (registry == "skills") return "skill node";
    if (registry == "buffs") return "buff";
    if (registry == "abilities") return "ability";
    if (registry == "storage") return "container";
    if (registry == "spawns") return "spawner";  // round 3 (G11)
    if (registry == "movement") return "player template";  // 0.2.0-dev.32.1
    if (registry == "balance") return "balance table";
    if (registry == "fishing") return "fishing entry";
    return "entry";
}
// the entries of a registry, said in a refusal ("only some <entries> have one"): its name, or the word for one entry in plural
std::string entries_word(const std::string& registry) {
    return registry == "storage"    ? "containers"
           : registry == "spawns"   ? "spawners"           // round 3 (G11)
           : registry == "movement" ? "player templates"  // 0.2.0-dev.32.1
                                    : registry;
}

std::string num_key(const std::string& registry, uint32_t num) { return registry + "|" + std::to_string(num); }

// The Gate: a mod's generation this start (the stage's order rows); 0 for a mod they do not name.
uint8_t generation_of(const std::string& mod) {
    if (!g.in) return 0;
    const auto it = g.in->generations.find(mod);
    return it == g.in->generations.end() ? 0 : it->second;
}
// dev.32 R2d: the base entry of a Kiln id (the stage's base model), or nullptr.
const registry::BaseModel::Entry* base_entry(const std::string& registry, const std::string& id) {
    const auto reg = g.in->base.registries.find(registry);
    if (reg == g.in->base.registries.end()) return nullptr;
    for (const auto& e : reg->second)
        if (e.id == id) return &e;
    return nullptr;
}
// The spec of a raw map key's value on one entry: its kind there (map_key_spec), from the entry's map as the base holds it.
// nullopt: the entry carries no such key.
std::optional<FieldSpec> map_key_spec_of(const registry::FieldRef& fr) {
    std::string map, key, kind;
    std::vector<std::string> values;
    if (!registry::map_key_of(fr.field, &map, &key)) return std::nullopt;
    const registry::BaseModel::Entry* e = base_entry(fr.registry, fr.id);
    const registry::RegistrySpec* rs = g.in->schema->registry(fr.registry);
    const FieldSpec* mf = rs ? rs->field(map) : nullptr;
    const auto mv = e ? e->fields.find(map) : decltype(e->fields.end()){};
    if (!e || !mf || mv == e->fields.end() || !registry::map_cell(mv->second, key, &kind, nullptr, &values)) return std::nullopt;
    return registry::map_key_spec(fr.field, kind, values, mf->applies);
}

// The registry's rows of a field, in chain order. A replayed package's stand-in rows are left out (J3c: their values lie below
// every pack, as store layers of their own, so the registry's layer reads them in the value below); while the stand-ins are
// put (standin_mode), only the rows of the package being put.
std::vector<const ChainRow*> registry_rows(const registry::FieldOutcome& fo) {
    std::vector<const ChainRow*> out;
    for (const ChainRow& r : fo.chain) {
        if (r.kind != registry::WriterKind::Registry && r.kind != registry::WriterKind::Check) continue;
        if (g.standin_mode ? (r.stand_in && r.mod == g.standin_mod) : !r.stand_in) out.push_back(&r);
    }
    return out;
}

// One refusal per (field, reason): the edit that could not be written live.
void refuse_rows(const registry::FieldRef& fr, const std::string& mod, const std::string& source, registry::Stage stage, uint32_t n, const std::string& why) {
    if (g.reading) { g.read_reason = why; return; }
    if (g.standin_mode) {  // J3c: one field of a replayed package refused takes the whole package out of this world
        if (g.standin_fail.empty()) g.standin_fail = not_exact_reason(why) ? why : fr.text() + ": " + why;
        return;
    }
    const std::string key = fr.text() + "|" + why;
    if (!(g.planning ? g.planning->refused_keys : g.refused_keys).insert(key).second) return;
    registry::Refusal r;
    r.mod = mod, r.source = source, r.stage = stage, r.n = n;
    r.registry = fr.registry, r.id = fr.id, r.raw = registry::is_raw_field(fr.field);
    r.field = r.raw ? fr.field.substr(4) : fr.field;
    const bool said = why.size() >= 11 && why.compare(why.size() - 11, 11, "not applied") == 0;
    r.reason = not_exact_reason(why) ? why : fr.text() + ": " + why + (said ? "" : "; this edit was not applied");
    (g.planning ? g.planning->refused : g.refused).push_back(std::move(r));
}
void refuse(const registry::FieldRef& fr, const std::vector<const ChainRow*>& rows, const std::string& why) {
    if (rows.empty()) return refuse_rows(fr, "", "", registry::Stage::Alter, 0, why);
    refuse_rows(fr, rows.back()->mod, rows.back()->source, rows.back()->stage, rows.back()->n, why);
}

// The game entry of a Kiln id in this world.
const Entry* find_entry(const std::string& registry, const std::string& id, std::string* guid_out) {
    const uint32_t kind = kind_of(registry);
    if (!kind) return nullptr;
    if (g.initializing_entry && g.initializing_ref == registry::EntryRef{registry, id}) return g.initializing_entry;
    const Registry& r = reg(kind);
    const std::string key = registry + "|" + id;
    std::string guid;
    if (auto it = g.in->ids.find(key); it != g.in->ids.end()) guid = it->second;
    const bool added = std::find(g.in->result.added.begin(), g.in->result.added.end(), registry::EntryRef{registry, id}) != g.in->result.added.end();
    if (guid.empty() && added && g.in->added_guid) guid = g.in->added_guid(registry, id);
    if (guid_out) *guid_out = guid;
    if (kind == KILN_CONTENT_DROPS) return guid.empty() ? nullptr : r.lookup(guid);
    if (auto it = g.in->nums.find(key); it != g.in->nums.end()) return r.get(it->second);
    if (guid.empty()) return nullptr;
    for (const Entry& e : r.entries)
        if (lower(guid_text(e.guid)) == lower(guid)) return &e;
    return nullptr;
}

// ---- values: Kiln <-> the game's ----
// The game's enum member name for a Kiln name (the row's values), and back.
std::string game_name(const rmap::Row* row, const std::string& kiln) {
    if (row)
        if (auto it = row->values.find(kiln); it != row->values.end()) return it->second;
    return kiln;
}
std::string kiln_name(const rmap::Row* row, const std::string& game) {
    if (row)
        for (auto& [k, v] : row->values)
            if (v == game || lower(v) == lower(game)) return k;
    return game;
}

Value to_kiln(const Field& f, const rmap::Row* row, const FieldSpec& spec, const uint8_t* bytes) {
    const KilnContentValue kv = decode(f, bytes);
    switch (spec.type) {
        case FieldType::Int:
            return Value::integer(kv.type == KILN_CV_FLOAT || kv.type == KILN_CV_TIME ? std::llround(as_double(kv)) : kv.i);
        case FieldType::Float: return Value::number(as_double(kv));
        case FieldType::Bool: return Value::boolean(kv.i != 0);
        case FieldType::Enum:
            if (f.en)
                for (auto& [n, x] : f.en->values)
                    if (x == kv.i) return Value::text(kiln_name(row, n));
            return Value::text(std::to_string(kv.i));
        default: return Value{};
    }
}

// A live refusal names Kiln's field and entry, never the game's member (owner's principle: mods and players see Kiln names;
// registry-fixes item 5). encode (refl.cpp) names the member it writes: its refusals here say "the game's storage of this
// field" instead, and kiln.log keeps the member at debug level for maintainers. `name`: the field as mods name it.
bool encode_kiln(const Field& f, const KilnContentValue& kv, uint8_t* out, std::string* why, const std::string& name) {
    if (encode(f, kv, out, why)) return true;
    // a kiln.gamedata slot's field has no member path (gd_value_slot): the encoder's text then has a hole where the member was
    // ("-1 does not fit  (32-bit ...)", review of R3c): its Kiln words are put in all the same
    if (!why) return false;
    LOGD("registry (live): %s: %s", name.c_str(), why->c_str());
    const std::string& m = f.path;
    if (why->rfind(m + " is read-only", 0) == 0) *why = "this field is read-only on this game build";
    else if (why->rfind(m + " cannot be written", 0) == 0) *why = "this field cannot be written on this game build";
    else if (const size_t at = why->find(" does not fit " + m); at != std::string::npos)
        *why = why->substr(0, at) + " does not fit the game's storage of this field" + why->substr(at + 14 + m.size());
    return false;
}
// The field as mods name it: "<registry>.<field>"; a raw member (the Advanced tier) is the member path the mod named.
std::string kiln_field_name(const registry::FieldRef& fr) {
    return registry::is_raw_field(fr.field) ? fr.field.substr(4) : fr.registry + "." + fr.field;
}

bool to_game(const Field& f, const rmap::Row* row, const FieldSpec& spec, const Value& v, uint8_t* out, std::string* why,
             const std::string& name) {
    KilnContentValue kv{};
    switch (spec.type) {
        case FieldType::Int:
            kv.type = KILN_CV_INT, kv.i = v.kind == Value::Int ? v.i : std::llround(v.as_double()), kv.f = static_cast<double>(kv.i);
            break;
        case FieldType::Float:
            kv.type = f.vt == KILN_CV_TIME ? KILN_CV_TIME : KILN_CV_FLOAT, kv.f = v.as_double();
            if (kv.type == KILN_CV_TIME && kv.f == 0) kv.type = KILN_CV_INT, kv.i = 0;  // 0 s (encode reads a TIME of f 0 from i)
            break;
        case FieldType::Bool: kv.type = KILN_CV_BOOL, kv.i = v.kind == Value::Bool ? v.b : v.as_double() != 0; break;
        case FieldType::Enum: {
            // review-registry-r3a (P45): the game's name of the value is looked up, the refusal names the Kiln field (`name`)
            const std::string game = game_name(row, v.t);
            bool found = false;
            if (f.en)
                for (auto& [n, x] : f.en->values)
                    if (!found && (n == game || lower(n) == lower(game))) kv.type = KILN_CV_INT, kv.i = x, found = true;
            if (!found) return *why = "\"" + v.t + "\" is not a value of " + name + " on this game build", false;
            break;
        }
        default: return *why = "this kind of field is not written live", false;
    }
    return encode_kiln(f, kv, out, why, name);
}

bool in_range(const FieldSpec& spec, const Value& v, std::string* why) {
    if (!v.numeric()) return true;
    const double d = v.as_double();
    if ((spec.min && d < *spec.min) || (spec.max && d > *spec.max) || !std::isfinite(d))
        return *why = "the result " + v.text_of() + " over the value below is outside the field's range", false;
    return true;
}

gear::Constants constants() {
    std::map<std::string, double> balance;
    if (auto it = g.in->base.registries.find("balance"); it != g.in->base.registries.end())
        for (const auto& entry : it->second)
            for (const auto& [field, value] : entry.fields)
                if (field.rfind("gear.", 0) == 0 && value.numeric()) balance[field] = value.as_double();
    for (const auto& [fr, fo] : g.in->result.fields)
        if (fr.registry == "balance" && fr.field.rfind("gear.", 0) == 0 && fo.result.numeric()) balance[fr.field] = fo.result.as_double();
    return registry::formulas::constants_of(balance);
}

// One field's binding: what every evaluated layer of it shares.
struct Binding {
    registry::FieldRef ref;
    std::vector<ChainRow> rows;  // the registry rows, in chain order (of one generation: band)
    // The Gate (DESIGN 3.2): 0 = generation-0 rows, one evaluated layer in the registry band over the packs (as before the
    // Gate); 1 = generation-1 rows, one evaluated layer in the store's stack band over everything below it, code included.
    uint8_t band = 0;
    FieldSpec spec;
    std::optional<rmap::Row> row;  // empty: a raw member
    uint32_t kind = 0;
    Entry entry;
};

bool fail(const std::shared_ptr<Binding>& b, const std::string& why) {
    const ChainRow& r = b->rows.back();
    refuse_rows(b->ref, r.mod, r.source, r.stage, r.n, why);
    return false;
}

// A live re-evaluation can fail over a value the stage did not see. Name the row that failed, not the chain's last row.
bool evaluate_binding(const std::shared_ptr<Binding>& b, const Value& below, Value* out, std::string* why) {
    const ChainRow* refused = nullptr;
    if (registry::evaluate(b->rows, below, b->spec, out, why, &refused)) return true;
    if (refused) refuse_rows(b->ref, refused->mod, refused->source, refused->stage, refused->n, *why);
    else fail(b, *why);
    return false;
}

std::string source_of(const Binding& b) {
    const ChainRow& r = b.rows.back();
    return (r.mod.empty() ? r.who : r.mod) + ": " + r.source + " (registry " + b.ref.registry + "[" + b.ref.id + "]." + b.ref.field + ")";
}

// The value a layer of band is computed over, at another slot of the same field (a list's other elements, an optional enum's
// other half): below the registry band for generation-0 rows (as before the Gate), below the stack band for generation-1 rows.
bool below_band(uint8_t band, uintptr_t addr, uint8_t n, uint8_t* out) {
    return band ? store_below_stack(addr, n, out) : store_below_registry(addr, n, out);
}
uint64_t band_seq(uint8_t band, uint32_t ordinal) { return band ? stack_seq(ordinal) : registry_seq(ordinal); }
bool LiveState::ValueCheck::ok() const {
    if (!ev || !*ev || !n || n > kSlotBytes) return true;
    uint8_t below[kSlotBytes] = {}, out[kSlotBytes] = {};
    std::string why;
    return below_band(band, addr, n, below) && (*ev)(below, n, out, &why);
}

// A prepared turn's put (g.planning): what store_put_eval would refuse (a slot it cannot read, one of another size) is refused
// the same; the layer is kept for the turn to put when it lands.
bool plan_put(const std::shared_ptr<Binding>& b, uint32_t kind, uint32_t id, int32_t field_index, int32_t sub, uintptr_t addr, uint8_t n, LayerEval ev) {
    uint8_t probe[kSlotBytes] = {};
    if (n == 0 || n > kSlotBytes || !rd(addr, probe, n)) return false;
    if (const uint8_t size = store_slot_size(addr); size && size != n) return false;
    LiveState::Planning::Put p;
    p.addr = addr, p.kind = kind, p.id = id, p.field = field_index, p.sub = sub, p.n = n;
    p.eval = std::make_shared<const LayerEval>(std::move(ev));
    p.source = source_of(*b), p.mod = b->rows.back().mod, p.band = b->band;
    g.planning->puts.push_back(std::move(p));
    return true;
}

// J3c: a stand-in's layer (standin_mode): evaluated once over the game's original bytes (nothing lies below a stand-in) and put as
// plain bytes in the band below every pack, under the package's own owner; an evaluation that refuses (fail(), refuse_rows) has
// set standin_fail, and the package comes off whole (put_stand_ins).
KilnOwner standin_owner(const std::string& mod) {
    auto it = g.standin_owners.find(mod);
    if (it == g.standin_owners.end()) {
        const std::string label = "kiln:registry-replay:" + mod;
        const KilnOwner o = g_api ? g_api->owner_create(KilnStr{label.data(), label.size()}) : static_cast<KilnOwner>(0x7E620001 + g.standin_owners.size());
        set_owner_label(o, "replay " + mod);
        it = g.standin_owners.emplace(mod, o).first;
    }
    return it->second;
}
bool put_standin(const std::shared_ptr<Binding>& b, uint32_t kind, uint32_t id, int32_t field_index, int32_t sub, uintptr_t addr, uint8_t n, const LayerEval& ev) {
    uint8_t below[kSlotBytes] = {}, out[kSlotBytes] = {};
    if (n == 0 || n > kSlotBytes) return false;
    if (const uint8_t size = store_slot_size(addr); size && size != n) return false;
    if (!store_game_original(addr, n, below) && !rd(addr, below, n)) return false;
    std::string why;
    if (!ev(below, n, out, &why)) {
        if (g.standin_fail.empty()) g.standin_fail = b->ref.text() + ": " + (why.empty() ? std::string("its value could not be evaluated") : why);
        return true;  // the package comes off whole: no field of it is refused alone
    }
    LayerModScope scope(b->rows.back().mod);
    const bool put = store_put(standin_owner(b->rows.back().mod), standin_seq(++g.standin_ordinal), kind, id, field_index, sub, addr, n, out, source_of(*b));
    if (put) g.standin_put.push_back(addr);
    return put;
}

bool put(const std::shared_ptr<Binding>& b, int32_t field_index, int32_t sub, uintptr_t addr, uint8_t n, LayerEval ev) {
    if (g.standin_mode) return put_standin(b, b->kind, b->entry.id, field_index, sub, addr, n, ev);
    if (g.reading) {
        if (g.initializing_entry) g.initialize_evals.insert_or_assign(addr, std::make_pair(n, std::move(ev)));
        else if (g.read_capture) (b->band ? g.read_stack_evals : g.read_evals).insert_or_assign(addr, std::move(ev));
        return true;
    }
    if (g.planning) return plan_put(b, b->kind, b->entry.id, field_index, sub, addr, n, std::move(ev));
    LayerModScope scope(b->rows.back().mod);
    return store_put_eval(registry_owner(), band_seq(b->band, ++g.ordinal), b->kind, b->entry.id, field_index, sub, addr, n, std::move(ev), source_of(*b));
}

bool put_at(const std::shared_ptr<Binding>& b, uint32_t kind, uint32_t id, int32_t field_index, int32_t sub, uintptr_t addr, uint8_t n, LayerEval ev) {
    if (g.standin_mode) return put_standin(b, kind, id, field_index, sub, addr, n, ev);
    if (g.reading) {
        if (g.initializing_entry) g.initialize_evals.insert_or_assign(addr, std::make_pair(n, std::move(ev)));
        else if (g.read_capture) (b->band ? g.read_stack_evals : g.read_evals).insert_or_assign(addr, std::move(ev));
        return true;
    }
    if (g.planning) return plan_put(b, kind, id, field_index, sub, addr, n, std::move(ev));
    LayerModScope scope(b->rows.back().mod);
    return store_put_eval(registry_owner(), band_seq(b->band, ++g.ordinal), kind, id, field_index, sub, addr, n, std::move(ev), source_of(*b));
}

const Schema& binding_schema(uint32_t kind) { return g.initializing_schema ? *g.initializing_schema : reg(kind).schema; }
int32_t index_of(uint32_t kind, const Field* f) { return static_cast<int32_t>(f - binding_schema(kind).fields.data()); }

void track_scalar(const std::shared_ptr<Binding>& b, uintptr_t addr, const Field& f) {
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{addr, f.bytes}},
        [b, f](const std::vector<SlotBytes>& bytes, std::vector<double>*) {
            return to_kiln(f, b->row ? &*b->row : nullptr, b->spec, bytes[0].data());
        }});
}

// ---- saves (registry/saves.h): a write that would change what existing saves hold ----
// Refuse: the layer is not written (the value under it stays), the edit refused for this entry with why. Guard: the matching
// stack or level guard goes on before the lowered maximum is written; where it cannot, the edit is refused for this entry. A read (no
// write) only evaluates.
bool save_check(const std::shared_ptr<Binding>& b, const Value& under, const Value& v, std::string* why) {
    if (!b->row) return true;  // a raw member (Advanced tier): composed with its field or refused at composition
    // review: a new entry's first values (its add's "fields", over the bytes of the entry it is like) are not an edit of
    // anything a save holds; a refusal here would refuse the whole entry. Its later edits are checked like any other.
    const bool level_bound = b->ref.registry == "items" && (b->ref.field == "levels.min" || b->ref.field == "levels.max");
    // Preparation still has the old g.in->result. Check sibling bounds only after the turn's composition is installed.
    if (level_bound && g.planning) g.planning->dependent = true;
    if (level_bound && !g.planning) {
        const bool is_min = b->ref.field == "levels.min";
        const std::string sibling = is_min ? "levels.max" : "levels.min";
        const Field* other = reg(b->kind).schema.find(is_min ? "itemLevelRange.maxLevel" : "itemLevelRange.minLevel");
        uint8_t bytes[kSlotBytes] = {};
        if (other && below_band(b->band, b->entry.addr + other->offset, other->bytes, bytes)) {
            Value bound = Value::number(as_double(decode(*other, bytes)));
            const registry::FieldRef ref{b->ref.registry, b->ref.id, sibling};
            if (g.initializing_values) {
                if (const auto it = g.initializing_values->find(sibling); it != g.initializing_values->end())
                    bound = registry::saves::of_json(*it);
            } else if (const auto it = g.in->result.fields.find(ref); it != g.in->result.fields.end()) {
                std::vector<ChainRow> rows;
                for (const auto& row : it->second.chain)
                    if (row.kind == registry::WriterKind::Registry && row.generation == b->band) rows.push_back(row);
                if (const auto* rs = registry_schema().registry("items"))
                    if (const auto* fs = rs->field(sibling)) bound = registry::evaluate(rows, bound, *fs);
            }
            if (const auto invalid = registry::saves::level_range(is_min ? v : bound, is_min ? bound : v))
                return *why = "saves: " + b->ref.text() + " " + invalid->text, false;
        }
    }
    if (g.initializing_entry) return true;
    const auto verdict = registry::saves::judge(b->ref.registry, b->ref.field, under, v);
    if (!verdict) return true;
    if (verdict->decision == registry::saves::Decision::Refuse) return *why = "saves: " + b->ref.text() + " " + verdict->text, false;
    if (verdict->decision != registry::saves::Decision::Guard || g.reading) return true;
    if (g.planning) return g.planning->guard = true;  // the turn lands the classic way, which switches the guard on first
    std::string w;
    const auto guard = verdict->guard == registry::saves::GuardKind::Level ? g_registry_level_guard : g_registry_stack_guard;
    if (guard && guard(&w)) return true;
    return *why = "saves: " + b->ref.text() + " " + verdict->unguarded + (w.empty() ? "" : " (" + w + ")"), false;
}

// ---- scalars: int, float, bool, time, enum; raw members ----
void bind_scalar(const std::shared_ptr<Binding>& b, const Field* f) {
    const Field fc = *f;
    LayerEval ev = [b, fc](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        const rmap::Row* row = b->row ? &*b->row : nullptr;
        const Value under = to_kiln(fc, row, b->spec, below);
        Value v;
        if (!evaluate_binding(b, under, &v, why)) return false;
        if (!in_range(b->spec, v, why) || !save_check(b, under, v, why) || !to_game(fc, row, b->spec, v, out, why, kiln_field_name(b->ref))) return fail(b, *why);
        return true;
    };
    if (!put(b, index_of(b->kind, f), -1, b->entry.addr + f->offset, f->bytes, std::move(ev))) fail(b, "the field is not readable");
    else track_scalar(b, b->entry.addr + f->offset, *f);
}

// ---- flags: a bitmask member as a set of Kiln names (the row's values), held in the schema's order ----
// The game's bit of a Kiln flag name on this build, or -1 when the game has no such value.
int flag_bit(const Field& f, const rmap::Row* row, const std::string& kiln) {
    const std::string name = game_name(row, kiln);
    if (f.en)
        for (auto& [n, x] : f.en->values)
            if ((n == name || lower(n) == lower(name)) && x >= 0 && x < 64) return static_cast<int>(x);
    return -1;
}
Value flags_kiln(const Field& f, const rmap::Row* row, const FieldSpec& spec, const uint8_t* bytes) {
    const uint64_t mask = static_cast<uint64_t>(decode(f, bytes).i);
    std::vector<Value> out;
    for (const std::string& n : spec.enum_values)
        if (const int bit = flag_bit(f, row, n); bit >= 0 && ((mask >> bit) & 1)) out.push_back(Value::text(n));
    return Value::of_list(std::move(out));
}
// The bits of the names in v over the value below; bits Kiln has no name for stay as the game has them.
bool flags_game(const Field& f, const rmap::Row* row, const FieldSpec& spec, const Value& v, const uint8_t* below, uint8_t* out, std::string* why,
                const std::string& name) {
    if (v.kind != Value::List) return *why = "a flags value is a list of names", false;
    uint64_t named = 0, set = 0;
    for (const std::string& n : spec.enum_values)
        if (const int bit = flag_bit(f, row, n); bit >= 0) named |= 1ull << bit;
    for (const Value& x : v.list) {
        const int bit = x.kind == Value::Text ? flag_bit(f, row, x.t) : -1;
        if (bit < 0) return *why = "\"" + (x.kind == Value::Text ? x.t : x.text_of()) + "\" is not a value of " + name + " on this game build", false;
        set |= 1ull << bit;
    }
    KilnContentValue kv{};
    kv.type = KILN_CV_INT;
    kv.i = static_cast<int64_t>((static_cast<uint64_t>(decode(f, below).i) & ~named) | set);
    kv.f = static_cast<double>(kv.i);
    return encode_kiln(f, kv, out, why, name);
}

void bind_flags(const std::shared_ptr<Binding>& b, const Field* f) {
    const Field fc = *f;
    LayerEval ev = [b, fc](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        const rmap::Row* row = b->row ? &*b->row : nullptr;
        Value v;
        if (!evaluate_binding(b, flags_kiln(fc, row, b->spec, below), &v, why)) return false;
        if (!flags_game(fc, row, b->spec, v, below, out, why, kiln_field_name(b->ref))) return fail(b, *why);
        return true;
    };
    const uintptr_t at = b->entry.addr + f->offset;
    if (!put(b, index_of(b->kind, f), -1, at, f->bytes, std::move(ev))) return (void)fail(b, "the field is not readable");
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{at, f->bytes}},
        [b, fc](const std::vector<SlotBytes>& bytes, std::vector<double>*) -> std::optional<Value> {
            return flags_kiln(fc, b->row ? &*b->row : nullptr, b->spec, bytes[0].data());
        }});
}

// ---- flag: one named bit of a bitmask, a bool (creatures.tameable; lane G7 of dev.32 round 3); the other bits stay as the
// game has them. `need` (optional): a member of the same entry that must not be all zero for the bit to be set (tameable:
// the pet interaction sequence; the game cannot tame a wild animal without one, nor without the Animal component, and on this
// build the one goes with the other: out/gate-g7/re/wildlife-census.json); clearing the bit is always accepted. ----
void bind_flag(const std::shared_ptr<Binding>& b, uint32_t kind, uint32_t id, int32_t field_index, uintptr_t at, const Field& f,
               uintptr_t req_at, const Field* need, std::string need_why) {
    const Field fc = f;
    const std::optional<Field> req = need ? std::optional<Field>(*need) : std::nullopt;
    LayerEval ev = [b, fc, req, req_at, need_why](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        const rmap::Row* row = b->row ? &*b->row : nullptr;
        const std::string kiln = row && row->values.size() == 1 ? row->values.begin()->first : std::string();
        const int bit = flag_bit(fc, row, kiln);
        if (bit < 0) return fail(b, *why = "\"" + kiln + "\" is not a bit of " + kiln_field_name(b->ref) + " on this game build");
        const uint64_t mask = static_cast<uint64_t>(decode(fc, below).i);
        const bool was = (mask >> bit) & 1;
        Value v;
        if (!evaluate_binding(b, Value::boolean(was), &v, why)) return false;
        if (v.kind != Value::Bool) return fail(b, *why = kiln_field_name(b->ref) + " is true or false");
        if (v.b && !was && req) {
            uint8_t rb[kSlotBytes] = {};
            const uint8_t n = static_cast<uint8_t>(std::min<size_t>(req->bytes, kSlotBytes));
            bool any = false;
            if (below_band(b->band, req_at, n, rb))
                for (uint8_t i = 0; i < n; ++i) any |= rb[i] != 0;
            if (!any) return fail(b, *why = need_why);
        }
        KilnContentValue kv{};
        kv.type = KILN_CV_INT;
        kv.i = static_cast<int64_t>(v.b ? mask | (1ull << bit) : mask & ~(1ull << bit));
        kv.f = static_cast<double>(kv.i);
        if (!encode_kiln(fc, kv, out, why, kiln_field_name(b->ref))) return fail(b, *why);
        return true;
    };
    if (!put_at(b, kind, id, field_index, -1, at, fc.bytes, std::move(ev))) return (void)fail(b, "the field is not readable");
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{at, fc.bytes}},
        [b, fc](const std::vector<SlotBytes>& bytes, std::vector<double>*) -> std::optional<Value> {
            const rmap::Row* row = b->row ? &*b->row : nullptr;
            const std::string kiln = row && row->values.size() == 1 ? row->values.begin()->first : std::string();
            const int bit = flag_bit(fc, row, kiln);
            if (bit < 0) return std::nullopt;
            return Value::boolean((static_cast<uint64_t>(decode(fc, bytes[0].data()).i) >> bit) & 1);
        }});
}

// ---- ref: one reference member (a GUID: an ObjectReference / TemplateReference, 16 bytes in one slot) as a Kiln id of the
// field's ref registry (lane G7 of dev.32 round 3: creatures.favoriteBait; generic for every scalar ref row). The game's GUID
// of an id comes from the stage's ids (g.in->ids "<registry>|<id>"); an id the stage does not know is refused, never
// written as a dangling reference; null (an optional ref) writes the zero GUID ("none"). `check` (optional, per row): a
// rule of the row's own on the id it names (favoriteBait: a bait template), refusing with its reason. ----
using RefCheck = bool (*)(const std::string& id, std::string* why);
// A "templates" reference also names an entry of the registries whose entries are templates (registry::kTemplateRegistries: a mod's
// own template, which is no templates entry), by the same GUID (spells-registry-builder, 32.37: items.placedTemplate).
Value ref_kiln(const std::string& reg, const uint8_t* bytes) {
    bool zero = true;
    for (int i = 0; i < 16; ++i) zero = zero && bytes[i] == 0;
    if (zero) return Value{};
    const std::string guid = lower(guid_text(bytes));
    auto it = g.kiln_by_guid.find(reg + "|" + guid);
    if (it == g.kiln_by_guid.end() && reg == "templates")
        for (const char* r : registry::kTemplateRegistries)
            if ((it = g.kiln_by_guid.find(std::string(r) + "|" + guid)) != g.kiln_by_guid.end()) break;
    if (it != g.kiln_by_guid.end()) return Value::text(it->second);
    // spells-registry-builder (32.37): a registry whose entries the id table names by their 32-bit id only (buffs: the BuffType's
    // id is the FNV-1a of its GUID, as the game keys it), so a reference to one (items.debuff) is read through that id
    if (reg == "buffs")
        if (const auto k = g.kiln_of.find(num_key(reg, fnv1a(bytes, 16))); k != g.kiln_of.end()) return Value::text(k->second);
    return Value::text("#guid:" + guid);
}
bool ref_guid(const std::string& reg, const Value& v, uint8_t out[16]) {
    if (v.kind != Value::Text || v.t.empty()) return false;
    if (v.t.rfind("#guid:", 0) == 0) return guid_parse(v.t.substr(6), out);
    auto it = g.in->ids.find(reg + "|" + v.t);
    if ((it == g.in->ids.end() || it->second.empty()) && reg == "templates")
        for (const char* r : registry::kTemplateRegistries)
            if ((it = g.in->ids.find(std::string(r) + "|" + v.t)) != g.in->ids.end() && !it->second.empty()) break;
    if (it != g.in->ids.end() && !it->second.empty()) return guid_parse(it->second, out);
    // a buff named by its 32-bit id only (every game buff: a BuffType record holds its id, no GUID): kiln.gamedata's entry's GUID where
    // it has one (a clone), else 16 bytes whose FNV-1a is the id. The game keeps no GUID of a buff and only hashes a reference to one
    // (applyBuff and getBuffType look the buff up by the FNV-1a of the reference's 16 bytes), so those bytes name the buff exactly
    // (debuff-perkhits, 32.37: items.debuff of Burning or Poisoned was refused as "no entry of buffs in this world")
    if (reg == "buffs")
        if (const auto n = g.in->nums.find(reg + "|" + v.t); n != g.in->nums.end() && n->second) {
            Entry e;
            // a new item's first values are written before the world's buffs are read: the start knows the buff's id, and the bytes with
            // that id name it whether or not it has a GUID of its own
            if (const auto read = gd_section_read_hook(); g.initializing_entry && read && !read(gd_section_of(reg)))
                return registry::buffref::bytes_with_fnv(n->second, out);
            if (!gd_section_entry(gd_section_of(reg), std::string(), n->second, &e)) return false;  // not a buff of this world
            if (std::any_of(e.guid, e.guid + 16, [](uint8_t x) { return x != 0; })) return std::memcpy(out, e.guid, 16), true;
            return registry::buffref::bytes_with_fnv(n->second, out);
        }
    return false;
}
// The registry's value of a 16-byte reference over the bytes below it: its GUID, the zero GUID for none (an optional ref), the bytes
// below when it changes nothing; an id the stage does not know is refused, never written as a dangling reference.
LayerEval ref_eval(const std::shared_ptr<Binding>& b, uint32_t bytes, RefCheck check) {
    const std::string reg = b->spec.ref;
    return [b, bytes, reg, check](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        const Value under = ref_kiln(reg, below);
        Value v;
        if (!evaluate_binding(b, under, &v, why)) return false;
        if (v == under) {  // nothing to change: the game's bytes stay as they are
            std::memcpy(out, below, bytes);
            return true;
        }
        if (v.kind == Value::None) {
            if (!b->spec.optional) return fail(b, *why = kiln_field_name(b->ref) + " names an entry (it cannot be cleared)");
            std::memset(out, 0, bytes);
            return true;
        }
        uint8_t guid[16] = {};
        if (!ref_guid(reg, v, guid))
            return fail(b, *why = (v.kind == Value::Text ? v.t : v.text_of()) + " is no entry of " + reg + " in this world");
        if (check && v.kind == Value::Text && !check(v.t, why)) return fail(b, *why);
        std::memcpy(out, guid, 16);
        return true;
    };
}
void bind_ref(const std::shared_ptr<Binding>& b, uint32_t kind, uint32_t id, int32_t field_index, uintptr_t at, const Field& f,
              RefCheck check) {
    const std::string reg = b->spec.ref;
    if (!put_at(b, kind, id, field_index, -1, at, f.bytes, ref_eval(b, f.bytes, check))) return (void)fail(b, "the field is not readable");
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{at, static_cast<uint8_t>(f.bytes)}},
        [reg](const std::vector<SlotBytes>& bytes, std::vector<double>*) -> std::optional<Value> { return ref_kiln(reg, bytes[0].data()); }});
}
// ---- ref of two members kept in step: [the 32-bit id, the reference] (spells-registry-builder, 32.37: items.ability, an item's
// sequence entry {sequenceId, sequence}). The reference is written as bind_ref writes one; the id follows it, the FNV-1a of the
// reference's 16 bytes (the game's id of a sequence, as kiln.gamedata keeps an ItemSequence's: gamedata_packs.cpp), evaluated over
// the reference's own value below the registry so the two never disagree; zero for none. ----
void bind_ref_pair(const std::shared_ptr<Binding>& b, const GdValueSlot& id, const GdValueSlot& ref) {
    const std::string reg = b->spec.ref;
    const uintptr_t ref_at = ref.addr;
    if (!put_at(b, ref.kind, ref.id, ref.field, -1, ref.addr, ref.f.bytes, ref_eval(b, ref.f.bytes, nullptr)))
        return (void)fail(b, "the field is not readable");
    const uint8_t band = b->band;
    LayerEval follow = [b, reg, ref_at, band](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        uint8_t under[kSlotBytes] = {};
        below_band(band, ref_at, 16, under);
        const Value was = ref_kiln(reg, under);
        Value v;
        if (!evaluate_binding(b, was, &v, why)) return false;
        if (v == was) return std::memcpy(out, below, 4), true;  // the registry changes nothing: the id below stays
        uint8_t guid[16] = {};
        if (v.kind != Value::None && !ref_guid(reg, v, guid))
            return fail(b, *why = (v.kind == Value::Text ? v.t : v.text_of()) + " is no entry of " + reg + " in this world");
        uint32_t h = 0;
        if (v.kind != Value::None) {
            h = 0x811c9dc5u;
            for (uint8_t x : guid) h = (h ^ x) * 0x01000193u;
        }
        std::memcpy(out, &h, 4);
        return true;
    };
    if (!put_at(b, id.kind, id.id, id.field, -1, id.addr, 4, std::move(follow))) return (void)fail(b, "the field's id is not readable");
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{ref.addr, 16}, {id.addr, 4}},
        [reg](const std::vector<SlotBytes>& bytes, std::vector<double>*) -> std::optional<Value> { return ref_kiln(reg, bytes[0].data()); }});
}
// fishing.spawnTable: the registry's entries are catches, spots and tables, and only a table can be rolled
bool spawn_table_check(const std::string& id, std::string* why) {
    if (id.rfind("game:table_", 0) == 0) return true;
    *why = id + " is not a spawn table (the game:table_* entries of fishing)";
    return false;
}
// creatures.favoriteBait: a wild animal senses only a placed bait entity of exactly this template; the game's baits are its
// FoodBait_* templates (docs/re/taming.md 2). A mod's own template (another namespace) is the mod's to make a bait.
bool bait_check(const std::string& id, std::string* why) {
    if (id.rfind("game:", 0) != 0 || id.rfind("game:foodbait_", 0) == 0) return true;
    *why = id + " is not a bait: a wild animal eats only a placed bait (the game's game:foodbait_* templates, or a mod's own)";
    return false;
}

// ---- optionalEnum: [the switch (bool), the enum], one Kiln name; "none" is the switch off, the enum then left as it is ----
Value optional_kiln(const Field& sw, const Field& en, const rmap::Row* row, const uint8_t* swb, const uint8_t* enb) {
    if (decode(sw, swb).i == 0) return Value::text("none");
    const int64_t x = decode(en, enb).i;
    if (en.en)
        for (auto& [n, v] : en.en->values)
            if (v == x) return Value::text(kiln_name(row, n));
    return Value::text(std::to_string(x));
}
// The game's value of a Kiln name other than "none", or nullopt when this build's enum has none.
std::optional<int64_t> optional_game(const Field& en, const rmap::Row* row, const std::string& kiln) {
    const std::string name = game_name(row, kiln);
    if (en.en && !name.empty())
        for (auto& [n, x] : en.en->values)
            if (n == name || lower(n) == lower(name)) return x;
    return std::nullopt;
}

void bind_optional_enum(const std::shared_ptr<Binding>& b, const Field* swf, const Field* enf) {
    const Field sw = *swf, en = *enf;
    const uintptr_t base = b->entry.addr;
    // the field's value over the values below the registry, `mine` (0: the switch, 1: the enum) taken from the slot evaluated
    auto value = [b, sw, en, base](int mine, const uint8_t* below, std::string* why) -> std::optional<Value> {
        uint8_t swb[kSlotBytes] = {}, enb[kSlotBytes] = {};
        if (mine == 0) std::memcpy(swb, below, sw.bytes); else below_band(b->band, base + sw.offset, sw.bytes, swb);
        if (mine == 1) std::memcpy(enb, below, en.bytes); else below_band(b->band, base + en.offset, en.bytes, enb);
        const rmap::Row* row = b->row ? &*b->row : nullptr;
        Value v;
        if (!evaluate_binding(b, optional_kiln(sw, en, row, swb, enb), &v, why)) return std::nullopt;
        if (v.kind != Value::Text) return *why = "an optional enum's value is one name", std::nullopt;
        if (v.t != "none" && !optional_game(en, row, v.t)) return *why = "\"" + v.t + "\" is not a value of " + kiln_field_name(b->ref) + " on this game build", std::nullopt;
        return v;
    };
    LayerEval sw_ev = [b, sw, value](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        const auto v = value(0, below, why);
        if (!v) return fail(b, *why);
        KilnContentValue kv{};
        kv.type = KILN_CV_BOOL, kv.i = v->t != "none", kv.f = static_cast<double>(kv.i);
        if (!encode_kiln(sw, kv, out, why, kiln_field_name(b->ref))) return fail(b, *why);
        return true;
    };
    LayerEval en_ev = [b, en, value](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        const auto v = value(1, below, why);
        if (!v) return fail(b, *why);
        if (v->t == "none") {  // the switch is off: the enum below stays
            std::memcpy(out, below, en.bytes);
            return true;
        }
        KilnContentValue kv{};
        kv.type = KILN_CV_INT, kv.i = *optional_game(en, b->row ? &*b->row : nullptr, v->t), kv.f = static_cast<double>(kv.i);
        if (!encode_kiln(en, kv, out, why, kiln_field_name(b->ref))) return fail(b, *why);
        return true;
    };
    if (!put(b, index_of(b->kind, swf), -1, base + sw.offset, sw.bytes, std::move(sw_ev)) ||
        !put(b, index_of(b->kind, enf), -1, base + en.offset, en.bytes, std::move(en_ev)))
        return (void)fail(b, "the field is not readable");
    // a roll reads the switch, then the enum: the switch turns on after the enum lands and off before it changes
    if (g.planning) {
        for (auto it = g.planning->puts.rbegin(); it != g.planning->puts.rend(); ++it)
            if (it->addr == base + sw.offset) { it->gate = true; break; }
    } else if (!g.reading) {
        store_set_gate(base + sw.offset);
    }
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{base + sw.offset, sw.bytes}, {base + en.offset, en.bytes}},
        [b, sw, en](const std::vector<SlotBytes>& bytes, std::vector<double>*) -> std::optional<Value> {
            return optional_kiln(sw, en, b->row ? &*b->row : nullptr, bytes[0].data(), bytes[1].data());
        }});
}

// ---- formulas: power, armor ----
void bind_formula(const std::shared_ptr<Binding>& b, const std::vector<const Field*>& inputs) {
    if (g.planning) g.planning->dependent = true;
    std::vector<Field> fs;
    for (const Field* f : inputs) fs.push_back(*f);
    const uintptr_t base = b->entry.addr;
    LayerEval ev = [b, fs, base](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        std::vector<double> in;
        in.push_back(as_double(decode(fs[0], below)));
        for (size_t k = 1; k < fs.size(); ++k) {
            uint8_t x[kSlotBytes] = {};
            if (!store_effective(base + fs[k].offset, fs[k].bytes, x)) {
                LOGD("registry (live): %s: the formula's input %s is not readable", b->ref.text().c_str(), fs[k].path.c_str());
                return fail(b, *why = "a value this field's formula reads is not readable");
            }
            in.push_back(as_double(decode(fs[k], x)));
        }
        const gear::Constants c = constants();
        double kiln = 0, game = 0;
        if (!registry::formulas::read(b->row->formula, in, c, &kiln)) return fail(b, *why = "the formula " + b->row->formula + " has no value for this entry");
        Value v;
        if (!evaluate_binding(b, Value::integer(std::llround(kiln)), &v, why)) return false;
        if (!in_range(b->spec, v, why)) return fail(b, *why);
        if (!registry::formulas::write(b->row->formula, v.as_double(), in, c, &game))
            return fail(b, *why = "the formula " + b->row->formula + " gives no game value for " + v.text_of());
        KilnContentValue kv{};
        kv.type = KILN_CV_FLOAT, kv.f = game;
        if (!encode_kiln(fs[0], kv, out, why, kiln_field_name(b->ref))) return fail(b, *why);
        return true;
    };
    if (!put(b, index_of(b->kind, inputs[0]), -1, base + fs[0].offset, fs[0].bytes, std::move(ev)))
        return (void)fail(b, "the field is not readable");
    std::vector<LiveSlot> slots;
    for (const Field& f : fs) slots.push_back({base + f.offset, f.bytes});
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, std::move(slots),
        [fs, formula = b->row->formula, c = constants()](const std::vector<SlotBytes>& bytes, std::vector<double>* effective) -> std::optional<Value> {
            std::vector<double> in;
            for (size_t i = 0; i < fs.size(); ++i) in.push_back(as_double(decode(fs[i], bytes[i].data())));
            double result = 0;
            if (!registry::formulas::read(formula, in, c, &result)) return std::nullopt;
            if (effective) *effective = std::move(in);
            return Value::integer(std::llround(result));
        }});
}

// ---- recipe lists: inputs, outputs ----
Value make_struct(std::vector<std::pair<std::string, Value>> kv) {
    std::sort(kv.begin(), kv.end(), [](auto& a, auto& b) { return a.first < b.first; });
    Value x;
    x.kind = Value::Struct;
    for (auto& [k, v] : kv) x.keys.push_back(k), x.list.push_back(std::move(v));
    return x;
}
// A game id as a Kiln id (an id the stage's table does not have is kept as "#<id>", so it goes back unchanged).
Value id_value(const std::string& registry, uint32_t num) {
    auto it = g.kiln_of.find(num_key(registry, num));
    return Value::text(it != g.kiln_of.end() ? it->second : "#" + std::to_string(num));
}
bool id_num(const std::string& registry, const Value& v, uint32_t* num) {
    if (v.kind != Value::Text || v.t.empty()) return false;
    if (v.t[0] == '#') return (*num = static_cast<uint32_t>(std::strtoul(v.t.c_str() + 1, nullptr, 10))) != 0;
    if (auto it = g.in->nums.find(registry + "|" + v.t); it != g.in->nums.end()) return *num = it->second, true;
    const Entry* e = find_entry(registry, v.t, nullptr);  // an entry a mod added: the id kiln.content gave its GUID
    if (!e) return false;
    *num = e->id;
    return true;
}

bool read_list(uintptr_t header, const uint8_t* hb, uint32_t which, std::vector<KilnContentStack>* out) {
    int32_t off = 0;
    uint32_t n = 0;
    std::memcpy(&off, hb, 4);
    std::memcpy(&n, hb + 4, 4);
    if (n > 256) return false;
    out->clear();
    const uint32_t stride = which == KILN_CONTENT_INPUTS ? RL.in_stride : RL.out_stride;
    for (uint32_t q = 0; q < n; ++q) {
        const uintptr_t p = header + static_cast<intptr_t>(off) + static_cast<uintptr_t>(q) * stride;
        KilnContentStack x{};
        if (which == KILN_CONTENT_INPUTS) {
            uint32_t ccount = 0;
            if (!rdv(p + RL.in_item, x.item) || !rdv(p + RL.in_count, x.count) || !rdv(p + RL.in_cat, x.category) || !rdv(p + RL.in_cat_count, ccount))
                return false;
            if (!x.item) x.count = ccount;
        } else if (!rdv(p + RL.out_item, x.item) || !rdv(p + RL.out_count, x.count)) {
            return false;
        }
        out->push_back(x);
    }
    return true;
}

Value list_value(const std::vector<KilnContentStack>& st, bool inputs) {
    std::vector<Value> l;
    for (const KilnContentStack& s : st) {
        if (s.item || !inputs) l.push_back(make_struct({{"count", Value::integer(s.count)}, {"item", id_value("items", s.item)}}));
        else l.push_back(make_struct({{"category", id_value("inputCategories", s.category)}, {"count", Value::integer(s.count)}}));
    }
    return Value::of_list(std::move(l));
}

bool stacks_of(const Value& v, bool inputs, std::vector<KilnContentStack>* out, std::string* why) {
    if (v.kind != Value::List) return *why = "no list", false;
    out->clear();
    for (const Value& e : v.list) {
        KilnContentStack s{};
        s.chance = 1;
        const Value* item = e.leaf("item");
        const Value* cat = e.leaf("category");
        const Value* count = e.leaf("count");
        s.count = s.count_max = count && count->numeric() ? static_cast<uint32_t>(std::llround(count->as_double())) : 1;
        if (item && item->kind == Value::Text) {
            if (!id_num("items", *item, &s.item)) return *why = "the item " + item->t + " is not in this world", false;
        } else if (inputs && cat && cat->kind == Value::Text) {
            if (!id_num("inputCategories", *cat, &s.category)) return *why = "the input category " + cat->t + " is not known on this game build", false;
        } else {
            return *why = inputs ? "an input needs an item or a category" : "an output needs an item", false;
        }
        out->push_back(s);
    }
    return true;
}

bool same_stacks(const std::vector<KilnContentStack>& x, const std::vector<KilnContentStack>& y) {
    if (x.size() != y.size()) return false;
    for (size_t i = 0; i < x.size(); ++i)
        if (x[i].item != y[i].item || x[i].category != y[i].category || x[i].count != y[i].count) return false;
    return true;
}

void bind_recipe_list(const std::shared_ptr<Binding>& b, uint32_t which) {
    struct Cache {
        std::vector<KilnContentStack> stacks;
        uint8_t hb[8] = {};
        bool have = false;
    };
    auto cache = std::make_shared<Cache>();
    const uintptr_t header = b->entry.addr + (which == KILN_CONTENT_INPUTS ? RL.input : RL.output);
    LayerEval ev = [b, cache, header, which](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        std::vector<KilnContentStack> now;
        if (!read_list(header, below, which, &now)) return fail(b, *why = "the list below is not readable");
        const bool inputs = which == KILN_CONTENT_INPUTS;
        Value v;
        if (!evaluate_binding(b, list_value(now, inputs), &v, why)) return false;
        std::vector<KilnContentStack> want;
        if (!stacks_of(v, inputs, &want, why)) return fail(b, *why);
        if (same_stacks(want, now)) {  // nothing changes over this value: the value below stays
            std::memcpy(out, below, 8);
            return true;
        }
        if (cache->have && same_stacks(want, cache->stacks)) {  // the list of last time: the same memory (near memory is never freed)
            std::memcpy(out, cache->hb, 8);
            return true;
        }
        if (recipe_list_header(b->entry, which, want, out, why) != KILN_OK) return fail(b, *why);
        cache->stacks = want, cache->have = true;
        std::memcpy(cache->hb, out, 8);
        return true;
    };
    if (!put(b, -1, static_cast<int32_t>(which), header, 8, std::move(ev)))
        return (void)fail(b, "the recipe is not readable");
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{header, 8}},
        [header, which](const std::vector<SlotBytes>& bytes, std::vector<double>*) -> std::optional<Value> {
            std::vector<KilnContentStack> stacks;
            if (!read_list(header, bytes[0].data(), which, &stacks)) return std::nullopt;
            return list_value(stacks, which == KILN_CONTENT_INPUTS);
        }});
}

bool zero_bytes(const uint8_t* p, size_t n) {
    for (size_t i = 0; i < n; ++i)
        if (p[i]) return false;
    return true;
}

// ---- drop tables: the leaves of each stack (entries[i].count.min, ...); a table keeps its game stacks ----
// G6b (drop-stack add, registry_entries.h): a list op may append stacks past the game's. kiln.content's new-content back-end makes
// them (inert) in the table's root group; the registry's layers give their counts, chance and weight like any stack's. The list is
// the game's stacks in walk order (drop_walk.h: Kiln's own stacks come after them; new items' stacks are code's, above the
// registry, and no entry of its list), then the appended ones in the order they were appended.
struct DropLeaf {
    const char* leaf;   // the element's leaf name
    const char* field;  // kiln.content's drops field
};
constexpr DropLeaf kDropLeaves[] = {{"chance", "spawnProbability"}, {"count.max", "countMax"}, {"count.min", "countMin"}, {"weight", "weight"}};
constexpr char kDropKeeps[] = "a drop table keeps its stacks (their items and their order): an edit changes their counts, chances and "
                              "weights, and may append new stacks at the end";

bool drop_fields(std::vector<const Field*>* fields, std::string* missing) {
    const Schema& sc = reg(KILN_CONTENT_DROPS).schema;
    for (const DropLeaf& l : kDropLeaves) {
        const Field* f = sc.find(l.field);
        if (!f) return *missing = l.field, false;
        fields->push_back(f);
    }
    return true;
}
std::vector<DropStackRef> game_stacks(uintptr_t table) {
    std::vector<DropStackRef> all, game;
    walk_drop_table(table, &all);
    for (const DropStackRef& r : all)
        if (!r.added) game.push_back(r);
    return game;
}
// One stack as a list element: its item and its leaves (bytes of each field).
template <class Leaf>
Value drop_entry(Value item, const std::vector<Field>& fields, Leaf leaf) {
    std::vector<std::pair<std::string, Value>> entry{{"item", std::move(item)}};
    for (size_t k = 0; k < fields.size(); ++k) {
        const Field& f = fields[k];
        const KilnContentValue cv = decode(f, leaf(k).data());
        entry.emplace_back(kDropLeaves[k].leaf, f.vt == KILN_CV_FLOAT ? Value::number(cv.f) : Value::integer(cv.i));
    }
    return make_struct(std::move(entry));
}
Value game_item(const DropStackRef& r) {
    uint32_t item = 0;
    rdv(r.addr + DL.s_item, item);
    return id_value("items", item);
}
// The game's stacks with their leaves below `band`.
Value game_list(const std::vector<DropStackRef>& refs, const std::vector<Field>& fs, uint8_t band) {
    std::vector<Value> list;
    for (const DropStackRef& r : refs)
        list.push_back(drop_entry(game_item(r), fs, [&](size_t k) {
            SlotBytes bytes{};
            below_band(band, r.addr + fs[k].offset, fs[k].bytes, bytes.data());
            return bytes;
        }));
    return Value::of_list(std::move(list));
}
// v keeps before's first `keep` elements' items in place and has `size` elements.
bool keeps_stacks(const Value& v, const Value& before, size_t keep, size_t size, std::string* why) {
    if (v.kind != Value::List || size < keep || v.list.size() != size || before.list.size() < keep) return *why = kDropKeeps, false;
    for (size_t i = 0; i < keep; ++i) {
        const Value *a = v.list[i].leaf("item"), *b = before.list[i].leaf("item");
        if (!a || !b || !(*a == *b)) return *why = kDropKeeps, false;
    }
    return true;
}

// What the registry's rows append: generation-0 rows over the game's stacks, then generation-1 rows over that (the bands' order,
// bind()). Within each band, GameStart pack edits apply and may clear/replace a cleared added table (whose base is empty); live
// edits (WorldLoad/ModLoad, source "live:...") always keep existing stacks and may only adjust fields or append.
struct DropTail {
    std::vector<Value> items;
    size_t band0 = 0;
    Value v0;
};
bool drop_tail(const registry::FieldOutcome& fo, const FieldSpec& spec, const Value& game, DropTail* t, std::string* why,
               bool allow_band1_failure = false, const ChainRow** failed_row = nullptr) {
    if (failed_row) *failed_row = nullptr;
    std::vector<const ChainRow*> rows[2];
    for (const ChainRow* r : registry_rows(fo)) rows[r->generation ? 1 : 0].push_back(r);
    auto items_of = [&](const Value& base_val, const Value& after) {
        t->items.clear();
        for (size_t i = base_val.list.size(); i < after.list.size(); ++i) {
            const Value* item = after.list[i].leaf("item");
            t->items.push_back(item ? *item : Value{});
        }
    };
    auto run_band = [&](size_t b, Value& cur, std::string* err) -> bool {
        for (const ChainRow* r : rows[b]) {
            if (is_live_row(*r) && !r->element.on &&
                (r->list == registry::ListOp::Clear || r->list == registry::ListOp::Remove ||
                 r->list == registry::ListOp::Replace || r->op.set)) {
                *err = kDropKeeps;
                if (failed_row) *failed_row = r;
                return false;
            }
            Value next;
            if (!registry::evaluate({*r}, cur, spec, &next, err)) {
                if (failed_row) *failed_row = r;
                return false;
            }
            if (next.kind != Value::List || !keeps_stacks(next, cur, cur.list.size(), next.list.size(), err)) {
                *err = kDropKeeps;
                if (failed_row) *failed_row = r;
                return false;
            }
            cur = std::move(next);
        }
        return true;
    };

    t->v0 = game;
    if (!run_band(0, t->v0, why)) return false;
    t->band0 = t->v0.list.size() - game.list.size();
    items_of(game, t->v0);

    Value v1 = t->v0;
    std::string b1_why;
    if (!run_band(1, v1, &b1_why)) {
        if (allow_band1_failure) return true;
        *why = b1_why;
        return false;
    }
    items_of(game, v1);
    return true;
}
bool append_items(const std::vector<Value>& items, std::vector<DropAppendItem>* out, std::string* why) {
    out->clear();
    for (const Value& v : items) {
        if (v.kind != Value::Text || v.t.empty()) return *why = "an appended stack must name its item", false;
        const Entry* e = find_entry("items", v.t, nullptr);
        if (!e) return *why = "the item " + v.t + " of an appended stack is not in this world", false;
        DropAppendItem x;
        x.item = e->id;
        std::memcpy(x.guid, e->guid, 16);
        out->push_back(x);
    }
    return true;
}
// An appended stack's leaf its append did not give: one of the item, always (as a new item's "drops", newcontent.cpp drop_adds).
Value appended_default(size_t k, const Value& element) {
    if (std::string(kDropLeaves[k].leaf) == "count.max")
        if (const Value* lo = element.leaf("count.min"); lo && lo->numeric()) return *lo;
    return std::string(kDropLeaves[k].leaf).rfind("count.", 0) == 0 ? Value::integer(1) : Value::number(1);
}
// registry_live_drop_appends (newcontent.cpp asks it, store lock held): the items the registry appends to the table now.
bool drop_appends_wanted(const Entry& table, std::vector<DropAppendItem>* out) {
    std::lock_guard lock(store_mutex());
    out->clear();
    if (!g.in || !g.in->schema) return false;
    const auto id = g.kiln_by_guid.find("drops|" + lower(guid_text(table.guid)));
    if (id == g.kiln_by_guid.end()) return false;
    const auto fo = g.in->result.fields.find(registry::FieldRef{"drops", id->second, "entries"});
    const registry::RegistrySpec* rs = g.in->schema->registry("drops");
    const FieldSpec* spec = rs ? rs->field("entries") : nullptr;
    if (fo == g.in->result.fields.end() || !spec) return false;
    // Fast-path: element-only edits (e.g. entries[*].count.max) can never append stacks; skip walking the table and drop_tail.
    const bool may_append = std::any_of(fo->second.chain.begin(), fo->second.chain.end(), [](const ChainRow& r) {
        return (r.kind == registry::WriterKind::Registry || r.kind == registry::WriterKind::Check) && !r.stand_in && !r.element.on &&
               (r.list == registry::ListOp::Append || r.list == registry::ListOp::Replace || r.op.set);
    });
    if (!may_append) return false;
    std::vector<const Field*> fp;
    std::string why;
    if (!drop_fields(&fp, &why)) return false;
    std::vector<Field> fs;
    for (const Field* f : fp) fs.push_back(*f);
    DropTail t;
    if (!drop_tail(fo->second, *spec, game_list(game_stacks(table.addr), fs, 0), &t, &why, true) || t.items.empty()) return false;
    return append_items(t.items, out, &why);
}
[[maybe_unused]] const bool g_drop_appends_wanted_hooked = (registry_live_drop_appends = &drop_appends_wanted, true);

// kiln#198 (content.h registry_drop_table_guid): a drops id as its table's GUID, from this start's ids (a game table's, or one a mod
// added: its stable GUID), for the drop-table reference a template clone takes in kiln.gamedata.
bool drop_table_guid_of(const std::string& id, uint8_t out[16], std::string* why) {
    std::lock_guard lock(store_mutex());
    if (!g.in) return *why = "the registry has not started", false;
    const auto it = g.in->ids.find("drops|" + lower(id));
    if (it == g.in->ids.end() || !guid_parse(it->second, out)) return *why = "the drops registry has no table " + id + " in this start", false;
    return true;
}
[[maybe_unused]] const bool g_drop_table_guid_hooked = (registry_drop_table_guid = &drop_table_guid_of, true);

uint64_t g_drop_eval_runs = 0;  // diagnostic/test counter: full evaluate_binding runs performed by bind_drops' LayerEval

std::vector<ChainRow> read_rows(const registry::FieldRef& ref);
void bind_drops(const std::shared_ptr<Binding>& b, const registry::FieldOutcome& fo) {
    std::vector<const Field*> fields;
    std::string missing;
    if (!drop_fields(&fields, &missing)) return (void)fail(b, std::string("the drop-table member ") + missing + " is missing on this game build");
    std::vector<Field> fs;
    fs.reserve(fields.size());
    for (const Field* f : fields) fs.push_back(*f);
    const std::vector<DropStackRef> refs = game_stacks(b->entry.addr);
    const size_t n = refs.size();
    const std::string tg = lower(guid_text(b->entry.guid));
    // Pre-resolve game stack item values once per bind instead of re-reading and looking them up on every slot evaluation.
    std::vector<Value> game_items;
    game_items.reserve(n);
    for (const DropStackRef& r : refs) game_items.push_back(game_item(r));
    Value game;
    {
        std::vector<Value> list;
        list.reserve(n);
        for (size_t j = 0; j < n; ++j)
            list.push_back(drop_entry(game_items[j], fs, [&](size_t k) {
                SlotBytes bytes{};
                below_band(0, refs[j].addr + fs[k].offset, fs[k].bytes, bytes.data());
                return bytes;
            }));
        game = Value::of_list(std::move(list));
    }
    // G6b: what the registry appends past the game's stacks, and where kiln.content made those stacks
    DropTail tail;
    std::string why;
    const ChainRow* bad = nullptr;
    // On a live read (g.reading && !g.read_capture), include the registry's active rows (just as bind_impact_add uses
    // read_rows) so stacks appended by kiln.content are decoded alongside the game's stacks.
    registry::FieldOutcome read_fo;
    const registry::FieldOutcome* tail_fo = &fo;
    if (g.reading && !g.read_capture) {
        read_fo.chain = read_rows(b->ref);
        if (!read_fo.chain.empty()) tail_fo = &read_fo;
    }
    if (!drop_tail(*tail_fo, b->spec, game, &tail, &why, b->band == 0, &bad)) {
        // a read binds its placeholder row (no edit) where no other mod's row is left (registry_live_read): it appends nothing,
        // and its slots' evaluations fall back to the value below as before the drop-stack add
        if (!g.reading) {
            if (bad) refuse_rows(b->ref, bad->mod, bad->source, bad->stage, bad->n, why);
            else fail(b, why);
            return;
        }
        tail = DropTail{};
        tail.v0 = game;
    }
    std::vector<uintptr_t> added;
    DropAppendState built;
    const bool have = nc_drop_appends && nc_drop_appends(b->entry.id, &built) && built.sig;
    if (tail_fo == &read_fo && !tail.items.empty()) {
        // a read shows the stacks that are there: where a mod's appended ones could not be made, the table's own still read
        std::vector<DropAppendItem> items;
        if (!append_items(tail.items, &items, &why) || !nc_drop_appends || !nc_drop_appends_refresh ||
            (have && built.sig == drop_appends_sig(items) && (!built.ok || built.stacks.size() != items.size()))) {
            tail = DropTail{};
            tail.v0 = game;
        }
    }
    bool refresh = false;  // kiln.content has to make the table's appended stacks again (or take them off)
    if (!tail.items.empty()) {
        if (g.standin_mode) return (void)fail(b, "a replayed drop list keeps the table's stacks");  // J3c: a package never appends
        std::vector<DropAppendItem> items;
        if (!append_items(tail.items, &items, &why)) return (void)fail(b, why);
        if (!nc_drop_appends || !nc_drop_appends_refresh)
            return (void)fail(b, "stacks are appended to drop tables by kiln.content's new content, which this build does not have");
        if (have && built.sig == drop_appends_sig(items)) {
            if (!built.ok) return (void)fail(b, "the appended stacks were not made: " + built.why);
            if (built.stacks.size() != items.size()) return (void)fail(b, "the appended stacks were not made as the registry appends them");
            added = built.stacks;
        } else {
            refresh = true;
        }
        if (!g.reading && !g.planning && !g.standin_mode) g.drop_appended.insert(tg);
    } else {
        refresh = have;  // appended before, no more now
    }
    if (refresh && !g.reading) {
        if (g.planning) g.planning->drop_appends = true;  // the turn lands the classic way: kiln.content makes them first
        else g.drop_refresh.insert(tg);
    }
    const size_t r0 = tail.band0, rall = tail.items.size();
    const size_t m = b->band ? n + r0 : n;          // the list this band's rows are evaluated over
    const size_t size = n + (b->band ? rall : r0);  // and what they make of it
    const registry::RegistrySpec* drops = g.in->schema->registry("drops");

    // Share drop-table evaluation state and an epoch-validated result cache across all 4 * bound slot lambdas,
    // turning a single flush from O(m^2 * E) (or O(m^3) across band 0 + band 1) into O(m * E).
    struct DropEvalShared {
        std::shared_ptr<Binding> b;
        std::vector<DropStackRef> all;
        std::vector<Field> fs;
        std::vector<FieldSpec> lspecs;
        size_t n = 0, m = 0, size = 0;
        std::vector<Value> item_values;  // size == all.size(): pre-resolved item values for game and appended stacks
        Value v0;
        uint8_t band = 0;
        struct Cache {
            uint64_t epoch = 0;
            bool valid = false;
            bool ok = false;
            Value result;
            std::string why;
            std::vector<SlotBytes> inputs;  // m * fs.size()
        } cache;

        Value build_list(const std::vector<SlotBytes>& inputs) const {
            std::vector<Value> list;
            list.reserve(m);
            const size_t nf = fs.size();
            for (size_t j = 0; j < m; ++j) {
                if (j >= all.size()) {
                    list.push_back(v0.list[j]);
                    continue;
                }
                list.push_back(drop_entry(item_values[j], fs, [&](size_t k) -> const SlotBytes& { return inputs[j * nf + k]; }));
            }
            return Value::of_list(std::move(list));
        }

        // Caller must hold store_mutex() across eval_for() and use of the returned pointer.
        const Value* eval_for(size_t i, size_t k, const uint8_t* below, Value* local_out, std::string* why) {
            const size_t nf = fs.size();
            const uint64_t cur_epoch = store_eval_epoch();
            if (cache.valid && cache.epoch == cur_epoch &&
                (i >= m || std::memcmp(below, cache.inputs[i * nf + k].data(), fs[k].bytes) == 0)) {
                if (!cache.ok) {
                    if (why) *why = cache.why;
                    return nullptr;
                }
                return &cache.result;
            }
            std::vector<SlotBytes> cur_inputs(m * nf);
            const size_t snap_stacks = std::min(m, all.size());
            for (size_t j = 0; j < snap_stacks; ++j)
                for (size_t l = 0; l < nf; ++l)
                    below_band(band, all[j].addr + fs[l].offset, fs[l].bytes, cur_inputs[j * nf + l].data());
            const bool synthetic = i < m && std::memcmp(below, cur_inputs[i * nf + k].data(), fs[k].bytes) != 0;
            if (synthetic) std::memcpy(cur_inputs[i * nf + k].data(), below, fs[k].bytes);
            const Value before = build_list(cur_inputs);
            Value v;
            std::string eval_why;
            ++g_drop_eval_runs;
            bool ok = evaluate_binding(b, before, &v, &eval_why);
            if (ok && !keeps_stacks(v, before, m, size, &eval_why)) ok = fail(b, eval_why);
            if (synthetic) {
                if (!ok) {
                    if (why) *why = eval_why;
                    return nullptr;
                }
                *local_out = std::move(v);
                return local_out;
            }
            cache.epoch = cur_epoch;
            cache.valid = true;
            cache.ok = ok;
            cache.why = eval_why;
            cache.inputs = std::move(cur_inputs);
            if (!ok) {
                cache.result = Value{};
                if (why) *why = cache.why;
                return nullptr;
            }
            cache.result = std::move(v);
            return &cache.result;
        }
    };

    auto shared = std::make_shared<DropEvalShared>();
    shared->b = b;
    shared->all = refs;  // the stacks of the list: the game's, then the appended ones made so far
    shared->all.reserve(n + added.size());
    for (uintptr_t a : added) shared->all.push_back(DropStackRef{a, 0, kDropAddedRegistry});
    shared->fs = fs;
    shared->lspecs.reserve(fs.size());
    for (size_t k = 0; k < fs.size(); ++k) {
        const FieldSpec* leaf_spec = drops ? drops->field(std::string("entries[].") + kDropLeaves[k].leaf) : nullptr;
        shared->lspecs.push_back(leaf_spec ? *leaf_spec : FieldSpec{});
    }
    shared->n = n;
    shared->m = m;
    shared->size = size;
    shared->v0 = std::move(tail.v0);
    shared->band = b->band;
    shared->item_values.reserve(shared->all.size());
    for (size_t j = 0; j < shared->all.size(); ++j)
        shared->item_values.push_back(j < n ? game_items[j] : tail.items[j - n]);

    const size_t bound = std::min(shared->all.size(), size);  // the stacks this band writes: its list's and those it appends, made so far
    for (size_t i = 0; i < bound; ++i)
        for (size_t k = 0; k < fs.size(); ++k) {
            LayerEval ev = [shared, i, k](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
                std::unique_lock<StoreMutex> lock(store_mutex(), std::defer_lock);
                if (!store_locked_here()) lock.lock();
                std::string local_why;
                std::string* w = why ? why : &local_why;
                Value local;
                const Value* res = shared->eval_for(i, k, below, &local, w);
                if (!res) return false;
                const Field& fk = shared->fs[k];
                const FieldSpec& lspec = shared->lspecs[k];
                const Value* given = res->list[i].leaf(kDropLeaves[k].leaf);
                if (!given && i < shared->n) return fail(shared->b, *w = std::string("no ") + kDropLeaves[k].leaf);
                const Value x = given ? *given : appended_default(k, res->list[i]);
                if (!in_range(lspec, x, w)) return fail(shared->b, *w);
                KilnContentValue kv{};
                if (fk.vt == KILN_CV_FLOAT) kv.type = KILN_CV_FLOAT, kv.f = x.as_double();
                else kv.type = KILN_CV_INT, kv.i = std::llround(x.as_double());
                if (!encode_kiln(fk, kv, out, w, kiln_field_name(shared->b->ref) + "[]." + kDropLeaves[k].leaf)) return fail(shared->b, *w);
                return true;
            };
            const uintptr_t at = shared->all[i].addr + fields[k]->offset;
            if (!put(b, index_of(KILN_CONTENT_DROPS, fields[k]), static_cast<int32_t>(i), at, fields[k]->bytes, std::move(ev)))
                fail(b, "a stack of the table is not readable");
            else
                if (!g.reading) (g.planning ? g.planning->table_addrs : g.table_addrs)[tg].push_back(at);
        }
    // review-gate-g6b: a new item's stack (NewContent "drops", kiln.content's own, past the game's stacks in the walk) is no entry of
    // the list, but an older mod's every-entry edit ("entries[*].count.max") reached it before G6b and still does (decision 5): the
    // generation-0 rows' [*] leaf edits, one evaluated layer per leaf over the value below the registry band, as before. Index edits
    // and list ops name the registry's entries only (before G6b an index could land on such a stack only by the walk's old order).
    std::vector<ChainRow> every;
    if (!b->band && !g.reading)
        for (const ChainRow& r : b->rows)
            if (r.element.on && r.element.all && !r.element.leaf.empty()) every.push_back(r);
    if (!every.empty()) {
        std::vector<DropStackRef> walk;
        walk_drop_table(b->entry.addr, &walk);
        for (size_t w = 0; w < walk.size(); ++w) {
            if (walk[w].added != kDropAddedContent) continue;
            const DropStackRef c = walk[w];
            for (size_t k = 0; k < fs.size(); ++k) {
                const FieldSpec lspec = shared->lspecs[k];
                const Field fk = fs[k];
                LayerEval ev = [b, every, c, fs, k, fk, lspec](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
                    const Value element = drop_entry(game_item(c), fs, [&](size_t j) {
                        SlotBytes bytes{};
                        if (j == k) std::memcpy(bytes.data(), below, fs[j].bytes);
                        else below_band(0, c.addr + fs[j].offset, fs[j].bytes, bytes.data());
                        return bytes;
                    });
                    Value v;
                    if (!registry::evaluate(every, Value::of_list({element}), b->spec, &v, why)) return fail(b, *why);
                    const Value* x = v.kind == Value::List && v.list.size() == 1 ? v.list[0].leaf(kDropLeaves[k].leaf) : nullptr;
                    if (!x) return std::memcpy(out, below, fk.bytes), true;
                    if (!in_range(lspec, *x, why)) return fail(b, *why);
                    KilnContentValue kv{};
                    if (fk.vt == KILN_CV_FLOAT) kv.type = KILN_CV_FLOAT, kv.f = x->as_double();
                    else kv.type = KILN_CV_INT, kv.i = std::llround(x->as_double());
                    if (!encode_kiln(fk, kv, out, why, kiln_field_name(b->ref) + "[]." + kDropLeaves[k].leaf)) return fail(b, *why);
                    return true;
                };
                const uintptr_t at = c.addr + fields[k]->offset;
                if (!put(b, index_of(KILN_CONTENT_DROPS, fields[k]), static_cast<int32_t>(w), at, fields[k]->bytes, std::move(ev)))
                    fail(b, "a stack of the table is not readable");
                else
                    (g.planning ? g.planning->table_addrs : g.table_addrs)[tg].push_back(at);
            }
        }
    }
    std::vector<registry::FieldRef> read_only_fields;
    auto& tf = g.reading ? read_only_fields : (g.planning ? g.planning->table_fields : g.table_fields)[tg];
    if (std::find(tf.begin(), tf.end(), b->ref) == tf.end()) tf.push_back(b->ref);
    std::vector<LiveSlot> slots;
    slots.reserve(shared->all.size() * fs.size());
    for (const DropStackRef& ref : shared->all)
        for (const Field& f : fs) slots.push_back({ref.addr + f.offset, f.bytes});
    // an appended stack whose leaves are all zero is not there yet (made inert, the registry's layers not on it): no element
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, std::move(slots),
        [count = shared->all.size(), fs = std::move(fs), n, item_values = shared->item_values](const std::vector<SlotBytes>& bytes, std::vector<double>*) {
            std::vector<Value> list;
            list.reserve(count);
            for (size_t i = 0; i < count; ++i) {
                const auto leaf = [&](size_t k) -> const SlotBytes& { return bytes[i * fs.size() + k]; };
                if (i >= n) {
                    bool inert = true;
                    for (size_t k = 0; k < fs.size(); ++k) inert = inert && zero_bytes(leaf(k).data(), fs[k].bytes);
                    if (inert) continue;
                }
                list.push_back(drop_entry(item_values[i], fs, leaf));
            }
            return Value::of_list(std::move(list));
        }});
}

// ---- perks (refList): five slots of a reference and an id, kept in step ----
uint64_t g_perk_eval_runs = 0;  // diagnostic/test counter: full evaluate_binding runs performed by bind_perks' LayerEval
Value perk_value(const uint8_t bytes[16]) {
    const std::string guid = lower(guid_text(bytes));
    auto it = g.kiln_by_guid.find("perks|" + guid);
    return Value::text(it != g.kiln_by_guid.end() ? it->second : "#guid:" + guid);
}
bool perk_guid(const Value& v, uint8_t out[16]) {
    if (v.kind != Value::Text) return false;
    if (v.t.rfind("#guid:", 0) == 0) return guid_parse(v.t.substr(6), out);
    auto it = g.in->ids.find("perks|" + v.t);
    return it != g.in->ids.end() && guid_parse(it->second, out);
}

void bind_perks(const std::shared_ptr<Binding>& b) {
    const Schema& sc = binding_schema(KILN_CONTENT_ITEMS);
    std::array<Field, 5> refs{}, ids{};
    for (int i = 0; i < 5; ++i) {
        const Field* r = sc.find("perkReferences[" + std::to_string(i) + "]");
        const Field* d = sc.find("perkIds[" + std::to_string(i) + "]");
        if (!r || !d || r->bytes != 16 || d->bytes != 4) {
            // Kiln words in the refusal, the game's members in kiln.log at debug level (registry-fixes item 5, P45)
            LOGD("registry (live): %s: perk slot %d: perkReferences[%d] / perkIds[%d] missing or not 16 / 4 bytes", b->ref.text().c_str(), i, i, i);
            return (void)fail(b, "this game build's items have no perk slots Kiln can write (Kiln's mapping of them needs an update)");
        }
        refs[static_cast<size_t>(i)] = *r, ids[static_cast<size_t>(i)] = *d;
    }
    const uintptr_t base = b->entry.addr;
    // Share perk evaluation state and an epoch-validated result cache across all 10 (5 ref + 5 id) slot lambdas,
    // avoiding 10x redundant list construction and evaluate_binding calls per item flush (P2-2).
    struct PerkEvalShared {
        std::shared_ptr<Binding> b;
        std::array<Field, 5> refs;
        uintptr_t base = 0;
        uint8_t band = 0;
        struct Cache {
            uint64_t epoch = 0;
            bool valid = false;
            bool ok = false;
            std::vector<Value> result;
            std::string why;
            std::array<std::array<uint8_t, 16>, 5> inputs{};
        } cache;

        // Caller must hold store_mutex() across eval_for() and use of the returned pointer.
        const std::vector<Value>* eval_for(int ref_slot, const uint8_t* below_ref, uint8_t own_out[16],
                                           std::vector<Value>* local_out, std::string* why) {
            const uint64_t cur_epoch = store_eval_epoch();
            if (cache.valid && cache.epoch == cur_epoch &&
                (!below_ref || std::memcmp(below_ref, cache.inputs[static_cast<size_t>(ref_slot)].data(), 16) == 0)) {
                if (own_out) std::memcpy(own_out, cache.inputs[static_cast<size_t>(ref_slot)].data(), 16);
                if (!cache.ok) {
                    if (why) *why = cache.why;
                    return nullptr;
                }
                return &cache.result;
            }
            std::array<std::array<uint8_t, 16>, 5> cur_inputs{};
            for (int i = 0; i < 5; ++i)
                below_band(band, base + refs[static_cast<size_t>(i)].offset, 16, cur_inputs[static_cast<size_t>(i)].data());
            const bool synthetic = below_ref && std::memcmp(below_ref, cur_inputs[static_cast<size_t>(ref_slot)].data(), 16) != 0;
            if (synthetic) std::memcpy(cur_inputs[static_cast<size_t>(ref_slot)].data(), below_ref, 16);
            if (own_out) std::memcpy(own_out, cur_inputs[static_cast<size_t>(ref_slot)].data(), 16);
            std::vector<Value> l;
            l.reserve(5);
            for (int i = 0; i < 5; ++i)
                if (!zero_bytes(cur_inputs[static_cast<size_t>(i)].data(), 16)) l.push_back(perk_value(cur_inputs[static_cast<size_t>(i)].data()));
            Value v;
            std::string eval_why;
            ++g_perk_eval_runs;
            bool ok = evaluate_binding(b, Value::of_list(std::move(l)), &v, &eval_why);
            if (ok && (v.kind != Value::List || v.list.size() > 5)) {
                eval_why = "an item has 5 perk slots";
                ok = fail(b, eval_why);
            }
            if (synthetic || store_eval_epoch() != cur_epoch) {
                if (!ok) {
                    if (why) *why = eval_why;
                    return nullptr;
                }
                *local_out = std::move(v.list);
                return local_out;
            }
            cache.epoch = cur_epoch;
            cache.valid = true;
            cache.ok = ok;
            cache.why = eval_why;
            cache.inputs = cur_inputs;
            if (!ok) {
                cache.result.clear();
                if (why) *why = cache.why;
                return nullptr;
            }
            cache.result = std::move(v.list);
            return &cache.result;
        }
    };
    auto shared = std::make_shared<PerkEvalShared>();
    shared->b = b;
    shared->refs = refs;
    shared->base = base;
    shared->band = b->band;
    for (int i = 0; i < 5; ++i) {
        LayerEval ref_ev = [shared, i](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
            std::unique_lock<StoreMutex> lock(store_mutex(), std::defer_lock);
            if (!store_locked_here()) lock.lock();
            std::string local_why;
            std::string* w = why ? why : &local_why;
            std::vector<Value> local;
            const std::vector<Value>* l = shared->eval_for(i, below, nullptr, &local, w);
            if (!l) return false;
            uint8_t gb[16] = {};
            if (static_cast<size_t>(i) < l->size() && !perk_guid((*l)[static_cast<size_t>(i)], gb))
                return fail(shared->b, *w = "the perk " + (*l)[static_cast<size_t>(i)].t + " is not known on this game build");
            std::memcpy(out, gb, 16);
            return true;
        };
        LayerEval id_ev = [shared, i](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
            std::unique_lock<StoreMutex> lock(store_mutex(), std::defer_lock);
            if (!store_locked_here()) lock.lock();
            std::string local_why;
            std::string* w = why ? why : &local_why;
            uint8_t own[16] = {};
            std::vector<Value> local;
            const std::vector<Value>* l = shared->eval_for(i, nullptr, own, &local, w);
            if (!l) return false;
            uint32_t id = 0;
            if (static_cast<size_t>(i) < l->size()) {
                uint8_t gb[16] = {};
                if (!perk_guid((*l)[static_cast<size_t>(i)], gb))
                    return fail(shared->b, *w = "the perk " + (*l)[static_cast<size_t>(i)].t + " is not known on this game build");
                if (std::memcmp(gb, own, 16) == 0) std::memcpy(&id, below, 4);  // the same perk as below: its id as it is
                else if (auto it = g.in->nums.find("perks|" + (*l)[static_cast<size_t>(i)].t); it != g.in->nums.end() && it->second) id = it->second;
                else id = fnv1a(gb, 16);
            }
            std::memcpy(out, &id, 4);
            return true;
        };
        put(b, index_of(KILN_CONTENT_ITEMS, sc.find(refs[static_cast<size_t>(i)].path)), -1, base + refs[static_cast<size_t>(i)].offset, 16, std::move(ref_ev));
        put(b, index_of(KILN_CONTENT_ITEMS, sc.find(ids[static_cast<size_t>(i)].path)), -1, base + ids[static_cast<size_t>(i)].offset, 4, std::move(id_ev));
    }
    std::vector<LiveSlot> slots;
    for (const Field& f : refs) slots.push_back({base + f.offset, f.bytes});
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, std::move(slots),
        [](const std::vector<SlotBytes>& bytes, std::vector<double>*) {
            std::vector<Value> list;
            for (const SlotBytes& ref : bytes)
                if (!zero_bytes(ref.data(), 16)) list.push_back(perk_value(ref.data()));
            return Value::of_list(std::move(list));
        }});
}

// A tooltip row's evaluation compares the value it follows with the value under its writer: the registry's layer with the value below
// the registry, a replayed package's stand-in (put_standin, effect replay) with the game's own value, since the stand-in lies below
// every pack and the registry (content.h kStandInSeq) and so in both of the registry's values (review-j3c: its row kept the game's
// number there)
// (the Gate: a generation-1 row's, in the stack band, with the value below the stack band: below_band)
void tip_under(bool standin, uint8_t band, uintptr_t at, uint8_t n, uint8_t* under) {
    if (!standin) return (void)below_band(band, at, n, under);
    if (!store_game_original(at, n, under)) rd(at, under, n);
}

// ---- impactConfig (staminaCost, manaCost): kiln.gamedata's item config value, its tooltip row following ----
std::string config_path(const std::string& config) {  // Kiln's config names as the game's config ids (as the model reads them)
    static const std::map<std::string, std::string> ids = {{"StaminaCost", "0x727d7f78"}, {"ManaCost", "0xaf236ece"}};
    const auto it = ids.find(config);
    return it == ids.end() ? config : it->second;
}

// ---- attr-gear R1: a config and a tooltip row added to an item that lacks them ----
// The order an add takes among the adds to one list: named fields by name, then raw map keys by id (registry.json and the docs
// say so: an added row's place in the tooltip, after the item's own rows).
std::string add_order(const registry::FieldRef& fr) {
    return (registry::is_map_key(fr.field) ? "1" : "0") + fr.field;
}
// Bounded LRU cache of list-copy headers per (header, band): near_alloc memory itself is never freed or overwritten
// (game threads read BlobArrays concurrently without locking), while evicting superseded C++ key copies prevents
// unbounded map growth across repeated re-evaluations (P2-3).
const std::array<uint8_t, 8>* find_list_copy(uintptr_t h, uint8_t band, const std::vector<uint8_t>& key) {
    const auto it = g.list_copies.find({h, band});
    if (it == g.list_copies.end()) return nullptr;
    auto& copies = it->second;
    for (auto c = copies.begin(); c != copies.end(); ++c) {
        if (c->first != key) continue;
        if (c + 1 != copies.end()) {
            auto entry = std::move(*c);
            copies.erase(c);
            copies.push_back(std::move(entry));
        }
        return &copies.back().second;
    }
    return nullptr;
}
void remember_list_copy(uintptr_t h, uint8_t band, std::vector<uint8_t>&& key, const std::array<uint8_t, 8>& hb) {
    auto& copies = g.list_copies[{h, band}];
    while (copies.size() >= LiveState::kMaxListCopiesPerHeader) copies.pop_front();
    copies.emplace_back(std::move(key), hb);
}
// The configs list header's layer (one per band and pass): the list below with this pass's added configs after it; a config
// already in the list below (another band's add) is not added twice. Its failure is its first binding's (`owner`).
LayerEval cfg_list_eval(uintptr_t h, uint8_t band, std::shared_ptr<Binding> owner) {
    return [h, band, owner](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        const auto it = g.cfg_adds.find({h, band});
        int32_t rel = 0;
        uint32_t n = 0;
        std::memcpy(&rel, below, 4), std::memcpy(&n, below + 4, 4);
        if (!rel) n = 0;
        if (it == g.cfg_adds.end() || it->second.empty()) return std::memcpy(out, below, 8), true;
        if (n > 100000) return fail(owner, *why = "the item's configs are not readable");
        struct El {
            uint32_t hash;
            uintptr_t data;
            uint32_t size;
        };
        std::vector<El> els;
        std::set<uintptr_t> have;
        const uintptr_t data = n ? h + static_cast<intptr_t>(rel) : 0;
        for (uint32_t i = 0; i < n; ++i) {
            uint8_t e[12] = {};
            if (!rd(data + static_cast<uintptr_t>(i) * 12, e, 12)) return fail(owner, *why = "the item's configs are not readable");
            El x{};
            int32_t r = 0;
            std::memcpy(&x.hash, e, 4), std::memcpy(&r, e + 4, 4), std::memcpy(&x.size, e + 8, 4);
            x.data = x.hash ? data + static_cast<uintptr_t>(i) * 12 + 4 + static_cast<intptr_t>(r) : 0;
            els.push_back(x), have.insert(x.data);
        }
        std::vector<LiveState::CfgAdd> adds = it->second;
        std::stable_sort(adds.begin(), adds.end(), [](const auto& a, const auto& b) { return a.order < b.order; });
        std::vector<uint8_t> key(below, below + 8);
        for (const auto& a : adds) {
            if (have.count(a.element) || !a.check.ok()) continue;  // in the list below already; a value the registry refuses
            have.insert(a.element);
            els.push_back({a.hash, a.element, a.size});
            key.insert(key.end(), reinterpret_cast<const uint8_t*>(&a.element), reinterpret_cast<const uint8_t*>(&a.element) + sizeof a.element);
        }
        if (els.size() == n) return std::memcpy(out, below, 8), true;
        if (const auto* hit = find_list_copy(h, band, key)) return std::memcpy(out, hit->data(), 8), true;
        uintptr_t lo = h, hi = h;  // the header points at the list, the list at every config, wherever each one is
        for (const El& x : els)
            if (x.data) lo = std::min(lo, x.data), hi = std::max(hi, x.data);
        auto* arr = static_cast<uint8_t*>(near_alloc_between(h, lo, hi, els.size() * 12));
        if (!arr) return fail(owner, *why = "no memory near the item's configs");
        gd::note_moved_list(reinterpret_cast<uintptr_t>(arr), els.size() * 12, h);
        for (size_t i = 0; i < els.size(); ++i) {
            const uintptr_t el = reinterpret_cast<uintptr_t>(arr) + i * 12;
            const int64_t r = els[i].data ? static_cast<int64_t>(els[i].data) - static_cast<int64_t>(el + 4) : 0;
            if (r < INT32_MIN || r > INT32_MAX) return fail(owner, *why = "the item's configs are out of reach");
            const int32_t r32 = static_cast<int32_t>(r);
            std::memcpy(arr + i * 12, &els[i].hash, 4), std::memcpy(arr + i * 12 + 4, &r32, 4), std::memcpy(arr + i * 12 + 8, &els[i].size, 4);
        }
        const int64_t hr = static_cast<int64_t>(reinterpret_cast<uintptr_t>(arr)) - static_cast<int64_t>(h);
        if (hr < INT32_MIN || hr > INT32_MAX) return fail(owner, *why = "the item's configs are out of reach");
        std::array<uint8_t, 8> hb{};
        const int32_t h32 = static_cast<int32_t>(hr);
        const uint32_t count = static_cast<uint32_t>(els.size());
        std::memcpy(hb.data(), &h32, 4), std::memcpy(hb.data() + 4, &count, 4);
        remember_list_copy(h, band, std::move(key), hb);
        std::memcpy(out, hb.data(), 8);
        return true;
    };
}
// The tooltip rows header's layer (one per band and pass): the rows below, each with the number its slot's layers give now (a row
// the registry or a pack follows a config with), then this pass's rows: a row whose loca id the list below has takes the number
// there, any other goes after the item's own rows. Its failure is its first binding's (`owner`).
LayerEval row_list_eval(uintptr_t h, uint8_t band, std::shared_ptr<Binding> owner) {
    return [h, band, owner](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        const auto it = g.row_adds.find({h, band});
        const auto lay = g.row_lists.find(h);
        int32_t rel = 0;
        uint32_t n = 0;
        std::memcpy(&rel, below, 4), std::memcpy(&n, below + 4, 4);
        if (!rel) n = 0;
        if (it == g.row_adds.end() || it->second.empty() || lay == g.row_lists.end()) return std::memcpy(out, below, 8), true;
        const GdItemRows& L = lay->second;
        if (n > 4096 || L.size == 0) return fail(owner, *why = "the item's tooltip rows are not readable");
        const uintptr_t data = n ? h + static_cast<intptr_t>(rel) : 0;
        std::vector<uint8_t> rows(static_cast<size_t>(n) * L.size);
        std::unordered_map<uint32_t, size_t> row_by_loca;
        row_by_loca.reserve(static_cast<size_t>(n) + it->second.size());
        for (uint32_t i = 0; i < n; ++i) {
            uint8_t* r = rows.data() + static_cast<size_t>(i) * L.size;
            if (!rd(data + static_cast<uintptr_t>(i) * L.size, r, L.size)) return fail(owner, *why = "the item's tooltip rows are not readable");
            const uintptr_t val_addr = data + static_cast<uintptr_t>(i) * L.size + static_cast<uintptr_t>(L.value);
            int32_t v = 0;
            if (store_has(val_addr) && store_effective(val_addr, 4, reinterpret_cast<uint8_t*>(&v)))
                std::memcpy(r + L.value, &v, 4);
            uint32_t id = 0;
            std::memcpy(&id, r + L.loca, 4);
            row_by_loca.try_emplace(id, static_cast<size_t>(i));  // preserve first-match semantics
        }
        std::vector<LiveState::RowAdd> adds = it->second;
        std::stable_sort(adds.begin(), adds.end(), [](const auto& a, const auto& b) { return a.order < b.order; });
        bool changed = false;
        for (const auto& a : adds) {
            if (!a.check.ok()) continue;  // its value refused: no row for it
            uint8_t vb[kSlotBytes] = {};
            int32_t num = 0;
            if (!store_effective(a.value, a.vf.bytes, vb) || !row_number(a.spec, as_double(decode(a.vf, vb)), &num))
                return fail(owner, *why = "the tooltip row's number cannot be shown in its format");
            if (const auto hit = row_by_loca.find(a.spec.loca); hit != row_by_loca.end()) {
                uint8_t* r = rows.data() + hit->second * L.size;
                int32_t was = 0;
                std::memcpy(&was, r + L.value, 4);
                if (was != num) std::memcpy(r + L.value, &num, 4), changed = true;
                continue;
            }
            if (!a.spec.add) continue;
            const size_t idx = rows.size() / L.size;
            const size_t at = rows.size();
            rows.resize(at + L.size, 0);
            uint8_t* r = rows.data() + at;
            const uint32_t fmt = a.spec.format;
            std::memcpy(r + L.loca, &a.spec.loca, 4), std::memcpy(r + L.value, &num, 4), std::memcpy(r + L.format, &fmt, L.format_bytes);
            if (L.is_signed >= 0) r[L.is_signed] = a.spec.is_signed ? 1 : 0;
            row_by_loca.try_emplace(a.spec.loca, idx);
            changed = true;
        }
        if (!changed) return std::memcpy(out, below, 8), true;
        std::vector<uint8_t> key(below, below + 8);
        key.insert(key.end(), rows.begin(), rows.end());
        if (const auto* hit = find_list_copy(h, band, key)) return std::memcpy(out, hit->data(), 8), true;
        auto* mem = static_cast<uint8_t*>(near_alloc(h, rows.size()));
        if (!mem) return fail(owner, *why = "no memory near the item for its tooltip rows");
        gd::note_moved_list(reinterpret_cast<uintptr_t>(mem), rows.size(), h);
        std::memcpy(mem, rows.data(), rows.size());
        const int64_t hr = static_cast<int64_t>(reinterpret_cast<uintptr_t>(mem)) - static_cast<int64_t>(h);
        if (hr < INT32_MIN || hr > INT32_MAX) return fail(owner, *why = "the item's tooltip rows are out of reach");
        std::array<uint8_t, 8> hb{};
        const int32_t h32 = static_cast<int32_t>(hr);
        const uint32_t count = static_cast<uint32_t>(rows.size() / L.size);
        std::memcpy(hb.data(), &h32, 4), std::memcpy(hb.data() + 4, &count, 4);
        remember_list_copy(h, band, std::move(key), hb);
        std::memcpy(out, hb.data(), 8);
        return true;
    };
}
// One header's layer for this pass and band, put by its first binding (later bindings of the pass add to its list only). The
// configs header is a gate (store_set_gate): a flush writes it after the values of its entry, and not over one that did not land,
// so the game never takes an added config before its value.
bool put_list_layer(const std::shared_ptr<Binding>& b, uint32_t kind, uint32_t id, int32_t field, int32_t sub, uintptr_t h, bool cfg) {
    if (!g.add_layered.insert({h, b->band}).second) return true;
    if (!put_at(b, kind, id, field, sub, h, 8, cfg ? cfg_list_eval(h, b->band, b) : row_list_eval(h, b->band, b))) return false;
    if (cfg) store_set_gate(h);
    return true;
}
// A tooltip row shown for value slot `value` (the config's), written into the item's rows by the rows header's layer: where the
// item has a row with the loca id it takes the number there, else (spec.add) it goes after the item's own rows. Not in a read, a
// replayed package's stand-in (the package's own rows go with it: a limit) or a prepared turn (it lands the classic way).
bool add_row(const std::shared_ptr<Binding>& b, uintptr_t value, const Field& vf, const RowSpec& spec, std::vector<LiveSlot>* slots,
             const LiveState::ValueCheck& check = {}) {
    if (g.reading || g.standin_mode) return true;
    if (g.planning) return g.planning->dependent = true;
    GdItemRows L;
    std::string why;
    if (!gd_item_rows(b->entry, &L, &why)) {
        LOGD("registry (live): %s: %s", b->ref.text().c_str(), why.c_str());
        return true;  // an item build without rows Kiln can write: the value alone, as an item without a row has
    }
    g.row_lists[L.header] = L;
    auto& adds = g.row_adds[{L.header, b->band}];
    adds.push_back({add_order(b->ref), spec, value, vf, check});
    if (!put_list_layer(b, L.kind, L.id, L.field, kGdSubUi, L.header, false)) return fail(b, "the item's tooltip rows are not writable");
    if (slots) slots->push_back({L.header, 8});
    return true;
}
// The rows a read of a field with no place in this world evaluates (an item config the registry adds): every registry row of the
// field's chain, both bands, without a stand-in's (it lies below) or, for a pass read, the reading mod's own; nothing for a read
// whose own rows are all there is.
std::vector<ChainRow> read_rows(const registry::FieldRef& ref) {
    std::vector<ChainRow> out;
    const auto it = g.in->result.fields.find(ref);
    if (it == g.in->result.fields.end()) return out;
    for (const ChainRow& r : it->second.chain)
        if ((r.kind == registry::WriterKind::Registry || r.kind == registry::WriterKind::Check) && !r.stand_in && (g.read_exclude.empty() || r.mod != g.read_exclude))
            out.push_back(r);
    return out;
}
// A new item's first value (its add's "fields") that its like item has no place for: which field, and what to do instead.
std::string first_value_refusal(const std::shared_ptr<Binding>& b, const char* what) {
    const std::string name = kiln_field_name(b->ref);
    return name + " needs " + what + " its like item lacks, and a new item's first values do not add one: leave " + name +
           " out of them and edit the item once it is added";
}
// An item config the item lacks (attr-gear R1): kiln.gamedata builds it from its exemplar (gd_item_config_add), the registry puts it
// in the item's configs as its own layer of the list header (the list below, then the adds), and its value is an ordinary slot of
// the element (compare-before-write, rollback, Conflicts) evaluated as an existing config's is; its tooltip row is added beside it.
// The item's own value is none: a relative edit has no number to change there (composition refuses it, as before a world), so a
// value is added only by an absolute one. A read with no row of the registry's (or only the reader's own) reads null (P118).
void bind_impact_add(const std::shared_ptr<Binding>& b, const std::string& path, const std::optional<RowSpec>& row, const std::string& absent) {
    if (g.reading && !g.initializing_entry) {
        std::vector<ChainRow> rows = read_rows(b->ref);
        Value v;
        std::string w;
        if (rows.empty() || !registry::evaluate(rows, Value{}, b->spec, &v, &w) || v.kind == Value::None) {  // (a bool or an enum key too)
            g.read_absent = true;
            g.read_reason = absent;
            return;
        }
        fields_target().insert_or_assign(b->ref, LiveField{b->spec, {}, [v](const std::vector<SlotBytes>&, std::vector<double>*) { return std::optional<Value>(v); }});
        return;
    }
    if (g.initializing_entry) return (void)fail(b, first_value_refusal(b, "a config"));
    if (g.standin_mode) return (void)fail(b, "a replayed package does not add a config to an item that has none");
    if (g.planning) return (void)(g.planning->dependent = true);  // its layers read the pass's other adds: the turn lands the classic way
    GdConfigAdd a;
    std::string why;
    if (!gd_item_config_add(b->entry, path, row ? row->loca : 0, &a, &why)) {
        LOGD("registry (live): %s: %s", b->ref.text().c_str(), why.c_str());
        return (void)fail(b, "Kiln cannot add this config to the item: " + why);
    }
    const Field vf = a.value;
    // spells-registry-builder (32.37): a reference config (items.debuff, a BuffType) is a GUID, written as bind_ref writes one
    const bool is_ref = b->spec.type == registry::FieldType::Id;
    if (is_ref && (vf.bytes != 16 || !(vf.ref || vf.vt == KILN_CV_GUID)))
        return (void)fail(b, "Kiln cannot add this config to the item: the game's config of this id holds no reference on this game build");
    LayerEval ev = is_ref ? ref_eval(b, vf.bytes, nullptr) : LayerEval([b, vf](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        Value v;
        if (!evaluate_binding(b, to_kiln(vf, nullptr, b->spec, below), &v, why)) return false;
        if (vf.vt == KILN_CV_INT && v.numeric() && std::isfinite(v.as_double()) && std::trunc(v.as_double()) != v.as_double())
            return fail(b, *why = std::string(kNotExact) + b->ref.registry + "." + b->ref.field + " of " + b->ref.id +
                " is a whole number on this build; " + v.text_of() + " was not written");
        if (!in_range(b->spec, v, why) || !to_game(vf, nullptr, b->spec, v, out, why, kiln_field_name(b->ref))) return fail(b, *why);
        return true;
    });
    const LiveState::ValueCheck check{std::make_shared<const LayerEval>(ev), a.value_addr, static_cast<uint8_t>(vf.bytes), b->band};
    if (!put_at(b, a.kind, a.id, a.value_field, -1, a.value_addr, vf.bytes, std::move(ev))) return (void)fail(b, "the added config's value is not writable");
    auto& adds = g.cfg_adds[{a.header, b->band}];
    if (std::none_of(adds.begin(), adds.end(), [&](const LiveState::CfgAdd& x) { return x.element == a.element; }))
        adds.push_back({add_order(b->ref), a.element, a.hash, a.size, check});
    if (!put_list_layer(b, a.kind, a.id, a.header_field, kGdSubAdd, a.header, true)) return (void)fail(b, "the item's configs are not writable");
    // the field's slots: its value (what reads and the report decode), then the lists it is in, so a failed write or another writer
    // of either is this field's and its change's (P17, P44)
    std::vector<LiveSlot> slots = {{a.value_addr, static_cast<uint8_t>(vf.bytes)}, {a.header, 8}};
    if (!is_ref && row && row->loca && !add_row(b, a.value_addr, vf, *row, &slots, check)) return;
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, std::move(slots),
        [b, vf, is_ref](const std::vector<SlotBytes>& bytes, std::vector<double>*) {
            return std::optional<Value>(is_ref ? ref_kiln(b->spec.ref, bytes[0].data()) : to_kiln(vf, nullptr, b->spec, bytes[0].data()));
        }});
}

// `row`: the field's tooltip row (regmap "row"; a raw map key's from gear_rows.g.h): followed by the config's own row where the item
// pairs one with it (its loca tag), else written where the item has a row with that loca id, else added (row->add)
void bind_impact(const std::shared_ptr<Binding>& b, const std::string& path, const std::optional<RowSpec>& row = std::nullopt) {
    GdValueSlot s;
    std::string why;
    if (!gd_item_config_slot(b->entry, path, &s, &why)) {
        // an item without the config (an item that is no gem, no food, no caster) has none of the field: attr-gear R1 adds it for an
        // absolute value; a read of it in a world is null, as its base reads it before one (P52; review of J1c)
        if (s.absent) return bind_impact_add(b, path, row, why);
        return (void)fail(b, why);
    }
    // spells-registry-builder (32.37): a reference config (items.debuff, the BuffType a hit applies) is a GUID of the field's ref
    // registry, written as bind_ref writes one; it has no tooltip row
    if (b->spec.type == registry::FieldType::Id) {
        if (s.f.bytes != 16 || !(s.f.ref || s.f.vt == KILN_CV_GUID))
            return (void)fail(b, "the game's value of this config is not a reference on this game build");
        return bind_ref(b, s.kind, s.id, s.field, s.addr, s.f, nullptr);
    }
    const Field vf = s.f;
    LayerEval ev = [b, vf](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        Value v;
        if (!evaluate_binding(b, to_kiln(vf, nullptr, b->spec, below), &v, why)) return false;
        if (vf.vt == KILN_CV_INT && v.numeric() && std::isfinite(v.as_double()) && std::trunc(v.as_double()) != v.as_double())
            return fail(b, *why = std::string(kNotExact) + b->ref.registry + "." + b->ref.field + " of " + b->ref.id +
                " is a whole number on this build; " + v.text_of() + " was not written");
        if (!in_range(b->spec, v, why) || !to_game(vf, nullptr, b->spec, v, out, why, kiln_field_name(b->ref))) return fail(b, *why);
        return true;
    };
    // A new item's first value is written into its own unpublished copy, no layer lies over anything there: what the tooltip row
    // follows is this value over the like item's, whichever of the two is written first.
    const LayerEval first = g.initializing_entry ? ev : LayerEval{};
    SlotBytes likes{};
    if (first && !rd(s.addr, likes.data(), vf.bytes)) return (void)fail(b, "the config value is not readable");
    if (!put_at(b, s.kind, s.id, s.field, -1, s.addr, vf.bytes, std::move(ev))) return (void)fail(b, "the config value is not readable");
    track_scalar(b, s.addr, vf);
    if (!s.tip) {
        // attr-gear: a config the item has without its row (a staff's 0 s charge time): the field's row is written or added
        GdValueSlot own;
        if (first && row && row->loca && gd_item_row_slot(b->entry, row->loca, &own, &why)) {  // a row the item has takes the number
            put_at(b, own.kind, own.id, own.field, -1, own.addr, 4, [first, likes, vf, spec = *row](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
                SlotBytes now{};
                if (!first(likes.data(), vf.bytes, now.data(), why)) return false;
                int32_t n = 0;
                std::memcpy(&n, below, 4);
                if (std::memcmp(now.data(), likes.data(), vf.bytes) != 0 && !row_number(spec, as_double(decode(vf, now.data())), &n))
                    return *why = "the tooltip row's number cannot be shown in its format", false;
                std::memcpy(out, &n, 4);
                return true;
            });
        } else if (row && row->loca) {
            std::vector<LiveSlot> slots = {{s.addr, static_cast<uint8_t>(vf.bytes)}};
            if (!add_row(b, s.addr, vf, *row, &slots)) return;
            if (slots.size() > 1)
                fields_target().insert_or_assign(b->ref, LiveField{b->spec, std::move(slots),
                    [b, vf](const std::vector<SlotBytes>& bytes, std::vector<double>*) { return std::optional<Value>(to_kiln(vf, nullptr, b->spec, bytes[0].data())); }});
        }
        return;
    }
    if (g.planning) g.planning->dependent = true;
    const uintptr_t at = s.addr;
    const uint8_t format = s.tip_format;
    const bool standin = g.standin_mode;  // review-j3c: a stand-in's row follows it over the game's value (tip_under)
    LayerEval tip = [b, vf, at, format, standin, first, likes](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        uint8_t now[kSlotBytes] = {}, under[kSlotBytes] = {};
        if (first) {
            std::memcpy(under, likes.data(), vf.bytes);
            if (!first(under, vf.bytes, now, why)) return false;
        } else {
            store_effective(at, vf.bytes, now);
            tip_under(standin, b->band, at, vf.bytes, under);
        }
        if (std::memcmp(now, under, vf.bytes) == 0) {  // the registry changes nothing here: the row as it is below
            std::memcpy(out, below, 4);
            return true;
        }
        int64_t shown = 0;
        if (!gd_ui_scale(format, as_double(decode(vf, now)), &shown)) return *why = "the tooltip's format is unknown", false;
        const int32_t v32 = static_cast<int32_t>(std::clamp<int64_t>(shown, INT32_MIN, INT32_MAX));
        std::memcpy(out, &v32, 4);
        return true;
    };
    put_at(b, s.kind, s.id, -1, -1, s.tip, 4, std::move(tip));
}

// attr-gear: a field of an item's tooltip row alone (conv tooltipRow, items.attackSpeedShown): the row with the field's loca id, its
// number the field's value as the row's format shows it (Duration: seconds in Kiln, ms in the row), read and written there; an item
// without the row gets one (spec.add), its number in a Kiln cell (an ordinary slot) the rows header's layer shows. Display only:
// nothing in the game reads a row.
void bind_row(const std::shared_ptr<Binding>& b, const RowSpec& spec) {
    GdValueSlot s;
    std::string why;
    auto value_of = [spec](const uint8_t* bytes) {
        int32_t n = 0;
        std::memcpy(&n, bytes, 4);
        return Value::number(row_value(spec, n));
    };
    LayerEval ev = [b, spec, value_of](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        Value v;
        if (!evaluate_binding(b, value_of(below), &v, why)) return false;
        int32_t n = 0;
        if (!v.numeric() || !in_range(b->spec, v, why) || !row_number(spec, v.as_double(), &n))
            return fail(b, why->empty() ? *why = "the value cannot be shown in the row's format" : *why);
        std::memcpy(out, &n, 4);
        return true;
    };
    auto decode_row = [value_of](const std::vector<SlotBytes>& bytes, std::vector<double>*) { return std::optional<Value>(value_of(bytes[0].data())); };
    if (gd_item_row_slot(b->entry, spec.loca, &s, &why)) {
        if (!put_at(b, s.kind, s.id, s.field, -1, s.addr, 4, std::move(ev))) return (void)fail(b, "the tooltip row is not writable");
        fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{s.addr, 4}}, decode_row});
        return;
    }
    if (!s.absent) return (void)fail(b, "this game build's items have no tooltip rows Kiln can write");
    const std::string absent = "the item has no such tooltip row (an absolute value adds one)";
    if (g.reading && !g.initializing_entry) {
        std::vector<ChainRow> rows = read_rows(b->ref);
        Value v;
        std::string w;
        if (rows.empty() || !registry::evaluate(rows, Value{}, b->spec, &v, &w) || !v.numeric()) return (void)(g.read_absent = true, g.read_reason = absent);
        fields_target().insert_or_assign(b->ref, LiveField{b->spec, {}, [v](const std::vector<SlotBytes>&, std::vector<double>*) { return std::optional<Value>(v); }});
        return;
    }
    if (g.initializing_entry) return (void)fail(b, first_value_refusal(b, "a tooltip row"));
    if (g.standin_mode) return (void)fail(b, "a replayed package does not add a tooltip row to an item that has none");
    if (g.planning) return (void)(g.planning->dependent = true);
    GdItemRows L;
    if (!gd_item_rows(b->entry, &L, &why)) return (void)fail(b, "this game build's items have no tooltip rows Kiln can write");
    uintptr_t& cell = g.row_cells[{L.header, spec.loca}];
    if (!cell) cell = reinterpret_cast<uintptr_t>(near_alloc(L.header, 8));  // its own number, kept for the process (never freed)
    if (!cell) return (void)fail(b, "Kiln has no memory left for the row");
    const LiveState::ValueCheck check{std::make_shared<const LayerEval>(ev), cell, 4, b->band};
    if (!put_at(b, L.kind, L.id, L.field, -1, cell, 4, std::move(ev))) return (void)fail(b, "the tooltip row is not writable");
    Field cf;
    cf.bytes = 4, cf.vt = KILN_CV_INT, cf.is_signed = true, cf.writable = true;
    RowSpec shown = spec;
    shown.shown = 0;  // the cell holds the row's number itself
    shown.scale = 1, shown.base = 0;
    std::vector<LiveSlot> slots = {{cell, 4}};
    if (!add_row(b, cell, cf, shown, &slots, check)) return;
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, std::move(slots), decode_row});
}

// ---- unlock: "always" clears the recipe's knowledge requirement, "game" keeps the game's ----
// The conversion is registry/live_conv.h's (client-only step 3: lifted so the offline client proof runs the same function).
static_assert(registry::liveconv::kMaxBytes == kSlotBytes, "live_conv.h's widest slot is the store's");
void bind_unlock(const std::shared_ptr<Binding>& b) {
    const Schema& sc = reg(KILN_CONTENT_RECIPES).schema;
    const auto it = sc.special.find(registry::liveconv::kUnlockMember);
    const uint32_t size = g_registry_type_size("keen::KnowledgeQueryData");
    if (it == sc.special.end() || size == 0 || size > kSlotBytes) return (void)fail(b, "this game build's recipes have no knowledge requirement Kiln can write");
    const uintptr_t at = b->entry.addr + it->second;
    LayerEval ev = [b, at](const uint8_t* below, uint8_t n, uint8_t* out, std::string* why) {
        uint8_t orig[kSlotBytes] = {};
        if (!store_original(at, n, orig)) std::memcpy(orig, below, n);
        Value v;
        if (!evaluate_binding(b, registry::liveconv::unlock_value(below, n), &v, why)) return false;
        if (!registry::liveconv::unlock_bytes(v, below, orig, n, out, why)) return fail(b, *why);
        return true;
    };
    if (!put(b, -1, kSubUnlock, at, static_cast<uint8_t>(size), std::move(ev))) return (void)fail(b, "the recipe is not readable");
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{at, static_cast<uint8_t>(size)}},
        [size](const std::vector<SlotBytes>& bytes, std::vector<double>*) { return registry::liveconv::unlock_value(bytes[0].data(), size); }});
}

// ---- one field ----
// A refusal of the mapping on this build: in Kiln words (the field and entry), the regmap path in kiln.log at debug level for
// maintainers, never in the refusal (owner's principle; registry-fixes item 5). The words keep the phrases the proof producer
// (RegistryProofTestMod.IsDisagreement) takes for a mapping that disagrees with the build: "is missing on this game build",
// "is not writable on this game build".
constexpr const char* kMappingUpdate = " (Kiln's mapping of it needs an update)";
void refuse_mapping(const registry::FieldRef& fr, const std::vector<const ChainRow*>& rows, const std::string& why, const std::string& member) {
    LOGD("registry (live): %s: %s (regmap path %s)", fr.text().c_str(), why.c_str(), member.c_str());
    refuse(fr, rows, why);
}

// ---- dev.32: gamedata-section registries (creatures, arsenals, perks, skills, buffs, abilities) ----
// A value of a gamedata entry: an evaluated layer on gamedata's slot of it (its store kind, so the content sync and the
// conflict report name it), compare-before-write and rollback as for every registry slot. A refusal names the Kiln field and
// entry; gamedata's own reason (game members) goes to kiln.log at debug level (P45).
bool section_slot(const std::shared_ptr<Binding>& b, uint32_t section, const std::vector<const ChainRow*>& rows, const std::string& path,
             GdValueSlot* s) {
    std::string why;
    if (gd_value_slot(section, b->entry, path, s, &why)) {
        if ((!g.reading || g.initializing_entry) && !s->f.writable) {
            refuse_mapping(b->ref, rows, "the game's value of this field is not writable on this game build", path);
            return false;
        }
        return true;
    }
    LOGD("registry (live): %s: %s (regmap path %s)", b->ref.text().c_str(), why.c_str(), path.c_str());
    if (s->absent) {  // this entry has none (a creature without a size of its own, a perk without a value): only it is refused
        if (g.reading) g.read_absent = true;  // a read of it is null, as the base reads it (registry_live_read)
        refuse(b->ref, rows, std::string("this ") + entry_word(b->ref.registry) + " has no value of this field (only some " + entries_word(b->ref.registry) + " have one)");
    } else
        refuse_mapping(b->ref, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, path);
    return false;
}

// review of R2d: the raw map key a named field is at on this entry in this world, as its binder finds it now: an impactConfig row
// naming one config of the entry ("shown": its one whole or fractional config; "program": the config its Impact program waits on;
// "0x<id>": that id). "" where it has none here, or the row names no one config. The base's covers (BaseModel::Entry::covers) say
// the same from the game's own records, read before any data pack; a pack that switched the entry's program or gave it another
// amount moves the named field to another key (or to none) in the world.
std::string live_named_key(uint32_t section, const Entry& entry, const rmap::Row& rw) {
    if (rw.conv != "impactConfig" || rw.paths.empty()) return {};
    std::string key;
    if (rw.config == registry::model::kShownConfig) {
        std::string path, why;
        if (!gd_shown_config(section, entry, rw.paths[0], &path, &why)) return {};
        const size_t dot = path.rfind('.');
        return dot != std::string::npos && registry::map_key_text(path.substr(dot + 1), &key) ? key : std::string();
    }
    if (rw.config == registry::model::kProgramConfig) {
        GdValueSlot ps;
        std::string why;
        uint8_t prog[16] = {};
        if (rw.paths.size() != 2 || !gd_value_slot(section, entry, rw.paths[1], &ps, &why) || ps.f.bytes != 16 || !rd(ps.addr, prog, 16)) return {};
        const auto it = rw.programs.find(guid_text(prog));
        return it != rw.programs.end() && registry::map_key_text(it->second, &key) ? key : std::string();
    }
    return registry::map_key_text(rw.config, &key) ? key : std::string();
}
// The named field whose place a raw map key is on this entry in this world (live_named_key over the registry's rows that name one
// config, live and mapped on this build), or "".
std::string live_named_field(const std::string& registry, uint32_t section, const Entry& entry, const std::string& key) {
    const auto rm = g.in->regmap->registries.find(registry);
    if (rm == g.in->regmap->registries.end()) return {};
    for (const auto& [field, rw] : rm->second.rows) {
        std::string why;
        if (rw.conv != "impactConfig" || rw.backend != rmap::Backend::Live || g.in->regmap->mapping(registry, field, &why) != rmap::Mapping::Mapped) continue;
        if (live_named_key(section, entry, rw) == key) return field;
    }
    return {};
}
// Whether a raw map key the base calls a named field's place still is in this world (true where Kiln cannot look: no gamedata
// section, the entry not in a world, no regmap row; the base's covers then stand).
bool covered_here(const std::string& registry, const std::string& id, const std::string& named, const std::string& key) {
    const uint32_t section = gd_section_of(registry);
    if (!section) return true;
    std::string guid;
    uint32_t num = 0;
    if (auto it = g.in->ids.find(registry + "|" + id); it != g.in->ids.end()) guid = lower(it->second);
    if (auto it = g.in->nums.find(registry + "|" + id); it != g.in->nums.end()) num = it->second;
    Entry e;
    if ((guid.empty() && !num) || !gd_section_entry(section, guid, num, &e)) return true;
    const auto rm = g.in->regmap->registries.find(registry);
    const auto row = rm == g.in->regmap->registries.end() ? decltype(rm->second.rows.end()){} : rm->second.rows.find(named);
    if (rm == g.in->regmap->registries.end() || row == rm->second.rows.end()) return true;
    return live_named_key(section, e, row->second) == key;
}

void bind_section_scalar(const std::shared_ptr<Binding>& b, const GdValueSlot& s) {
    const Field fc = s.f;
    LayerEval ev = [b, fc](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        const rmap::Row* row = b->row ? &*b->row : nullptr;
        const Value under = to_kiln(fc, row, b->spec, below);
        Value v;
        if (!evaluate_binding(b, under, &v, why)) return false;
        if (!in_range(b->spec, v, why) || !save_check(b, under, v, why) || !to_game(fc, row, b->spec, v, out, why, kiln_field_name(b->ref))) return fail(b, *why);
        return true;
    };
    if (!put_at(b, s.kind, s.id, s.field, -1, s.addr, fc.bytes, std::move(ev))) return (void)fail(b, "the field is not readable");
    track_scalar(b, s.addr, fc);
}

// perks.value: the perk's one whole or fractional config (impactConfig "shown"), as bind_impact: a fraction on a whole-number
// config refused with not_exact, never rounded; its tooltip row follows the value the registry gives.
void bind_section_impact(const std::shared_ptr<Binding>& b, const GdValueSlot& s) {
    const Field vf = s.f;
    LayerEval ev = [b, vf](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        Value v;
        if (!evaluate_binding(b, to_kiln(vf, nullptr, b->spec, below), &v, why)) return false;
        if (vf.vt == KILN_CV_INT && v.numeric() && std::isfinite(v.as_double()) && std::trunc(v.as_double()) != v.as_double())
            return fail(b, *why = std::string(kNotExact) + b->ref.registry + "." + b->ref.field + " of " + b->ref.id +
                " is a whole number on this build; " + v.text_of() + " was not written");
        if (!in_range(b->spec, v, why) || !to_game(vf, nullptr, b->spec, v, out, why, kiln_field_name(b->ref))) return fail(b, *why);
        return true;
    };
    if (!put_at(b, s.kind, s.id, s.field, -1, s.addr, vf.bytes, std::move(ev))) return (void)fail(b, "the value is not readable");
    track_scalar(b, s.addr, vf);
    if (!s.tip) return;
    const uintptr_t at = s.addr;
    const uint8_t format = s.tip_format;
    const bool standin = g.standin_mode;  // review-j3c: a stand-in's row follows it over the game's value (tip_under)
    LayerEval tip = [vf, at, format, band = b->band, standin](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        uint8_t now[kSlotBytes] = {}, under[kSlotBytes] = {};
        store_effective(at, vf.bytes, now);
        tip_under(standin, band, at, vf.bytes, under);
        if (std::memcmp(now, under, vf.bytes) == 0) {  // the registry changes nothing here: the row as it is below
            std::memcpy(out, below, 4);
            return true;
        }
        int64_t shown = 0;
        if (!gd_ui_scale(format, as_double(decode(vf, now)), &shown)) return *why = "the tooltip's format is unknown", false;
        const int32_t v32 = static_cast<int32_t>(std::clamp<int64_t>(shown, INT32_MIN, INT32_MAX));
        std::memcpy(out, &v32, 4);
        return true;
    };
    put_at(b, s.kind, s.id, -1, -1, s.tip, 4, std::move(tip));
}

// balance's scalar lists (inline u32 XP values, BlobArray u8 altar limits): only indexed values change, never a header.
// Project each element's chain onto its own scalar: the store supplies its below-band bytes, and scalar range/encoding
// failures refuse rather than being silently skipped by evaluate's whole-list element_step.
void bind_section_scalar_list(const std::shared_ptr<Binding>& b, uint32_t section, const std::vector<const ChainRow*>& rows) {
    const std::string& path = b->row->paths[0];
    uint32_t n = 0;
    std::string why;
    if (!gd_list_size(section, b->entry, path, &n, &why)) {
        LOGD("registry (live): %s: %s", b->ref.text().c_str(), why.c_str());
        return refuse_mapping(b->ref, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, path);
    }
    for (const ChainRow& row : b->rows) {
        if (!g.reading && (!row.element.on || !row.element.leaf.empty()))
            return (void)fail(b, std::string("the ") + entry_word(b->ref.registry) + " keeps its " + b->ref.field + " (only indexed values change)");
        if (row.element.on && !row.element.all && row.element.index >= n)
            return (void)fail(b, b->ref.field + " has no element " + std::to_string(row.element.index) + " here (it has " + std::to_string(n) + ")");
    }
    std::vector<GdValueSlot> slots(n);
    for (uint32_t i = 0; i < n; ++i) {
        if (!section_slot(b, section, rows, path + "[" + std::to_string(i) + "]", &slots[i])) return;
        if (slots[i].f.ref || slots[i].f.vt == KILN_CV_GUID)
            return refuse_mapping(b->ref, rows, std::string("the game's value of this field is not a plain value on this game build") + kMappingUpdate, path);
    }
    FieldSpec element = b->spec;
    element.type = b->spec.element, element.name = b->ref.field + "[]", element.element_fields.clear();
    std::vector<LiveSlot> live;
    std::vector<Field> fs;
    for (uint32_t i = 0; i < n; ++i) {
        const GdValueSlot& s = slots[i];
        std::vector<ChainRow> projected;
        for (const ChainRow& row : b->rows) {
            if (!row.element.on || (!row.element.all && row.element.index != i)) continue;
            ChainRow scalar = row;
            scalar.element = {}, scalar.element_spec.reset();
            if (scalar.game_base.kind == Value::List && i < scalar.game_base.list.size()) {
                Value base = scalar.game_base.list[i];
                scalar.game_base = std::move(base);
            }
            projected.push_back(std::move(scalar));
        }
        const Field f = s.f;
        LayerEval ev = [b, f, element, projected = std::move(projected)](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
            Value v;
            const ChainRow* refused = nullptr;
            if (!registry::evaluate(projected, to_kiln(f, nullptr, element, below), element, &v, why, &refused)) {
                if (refused) refuse_rows(b->ref, refused->mod, refused->source, refused->stage, refused->n, *why);
                else fail(b, *why);
                return false;
            }
            if (!in_range(element, v, why) || !to_game(f, nullptr, element, v, out, why, kiln_field_name(b->ref) + "[]")) return fail(b, *why);
            return true;
        };
        // A leaf slot (sub -1), named by gd_value_slot's exact [i] path, so gd_export emits scalar metadata, not a list header.
        if (!put_at(b, s.kind, s.id, s.field, -1, s.addr, f.bytes, std::move(ev))) return (void)fail(b, "an element is not readable");
        live.push_back({s.addr, f.bytes}), fs.push_back(f);
    }
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, std::move(live),
        [fs = std::move(fs), element](const std::vector<SlotBytes>& bytes, std::vector<double>*) -> std::optional<Value> {
            std::vector<Value> values;
            for (size_t i = 0; i < fs.size(); ++i) values.push_back(to_kiln(fs[i], nullptr, element, bytes[i].data()));
            return Value::of_list(std::move(values));
        }});
}

// An indexed/wildcard leaf edit claims that leaf; a whole-element or whole-list edit claims every leaf it replaces.
// A read's default row has neither an element nor a list/set op, so it claims nothing.
bool list_leaf_edited(const ChainRow& r, size_t index, const std::string& leaf) {
    if (r.element.on) return (r.element.all || r.element.index == index) && (r.element.leaf.empty() || r.element.leaf == leaf);
    return r.list != registry::ListOp::None || r.op.set;
}

// An element row of a list the live back-end writes leaf by leaf (arsenals.attacks[].chance, abilities' costs[].mana).
struct ListLeaf {
    std::string name, path;
    FieldSpec spec;
    rmap::Row row;  // the element row owns the conversion and the Kiln/game names, not the parent list row
};
// The list's element rows live on this build (*out), or why the live back-end refuses every edit of the list.
std::string list_leaves(const registry::FieldRef& ref, const rmap::RegistryMap& rm, bool variants, std::vector<ListLeaf>* out) {
    const std::string prefix = ref.field + "[].";
    const registry::RegistrySpec* rs = g.in->schema->registry(ref.registry);
    for (const auto& [fname, r] : rm.rows)
        if (fname.rfind(prefix, 0) == 0 && !r.paths.empty() && r.backend == rmap::Backend::Live && rs && rs->field(fname)) {
            // attr-gear R4: int, bool and ref leaves too (abilities' releases[].count.min, .consume, .skill)
            if (variants && r.conv != "time" && r.conv != "float" && r.conv != "flags" && r.conv != "impactConfig" && r.conv != "int" &&
                r.conv != "bool" && r.conv != "ref")
                return "the live back-end does not write " + r.conv + " fields of event lists yet";
            const std::string path = variants && r.conv == "impactConfig" ? r.paths[0] + "." + config_path(r.config) : r.paths[0];
            out->push_back({fname.substr(prefix.size()), path, *rs->field(fname), r});
        }
    return out->empty() ? "no field of its elements is mapped on this game build" : "";
}

// ---- a reference leaf of an event list (attr-gear R4: abilities' releases[].skill, .forbiddenSkill) ----
// A skill node has no GUID in the game's tree, only its 32-bit id, and the game takes a reference to one as the FNV-1a of its 16
// bytes (zero: none; docs/re/abilities.md section 15): any 16 bytes of that hash name the node. Such a reference reads as the
// node's Kiln id ("#guid:<guid>" when this start knows no node of that id: written back as it is). A write keeps the bytes below
// when they name the node already; else it takes the node's own GUID where the id table has one (a node a mod adds), else Kiln's
// 16 bytes for the node (node_ref_bytes); none is the zero GUID; a node this world's tree does not have is refused. A reference
// of another registry is by its GUID (ref_kiln, ref_guid).
bool ref_by_hash(const std::string& reg) { return reg == "skills"; }
Value node_ref_kiln(const std::string& reg, const uint8_t* bytes) {
    if (zero_bytes(bytes, 16)) return Value{};
    auto it = g.kiln_of.find(num_key(reg, fnv1a(bytes, 16)));
    return Value::text(it != g.kiln_of.end() ? it->second : "#guid:" + lower(guid_text(bytes)));
}
Value ref_leaf_kiln(const std::string& reg, const uint8_t* bytes) { return ref_by_hash(reg) ? node_ref_kiln(reg, bytes) : ref_kiln(reg, bytes); }
// Kiln's 16 bytes for a node: a fixed prefix, a counter byte, then four bytes such that the FNV-1a of all sixteen is the node's id.
// FNV-1a's step (h ^ b) * P is a bijection, so the last two bytes are taken backwards from the id (256 candidates for the state
// two bytes before the end) and the two before them met forwards (65536 states): one counter value in about 1.6 has a solution.
// The same node always gets the same bytes. False only for the id 0 (no reference has it: zero is none).
std::atomic<uint64_t> g_node_ref_searches{0};  // diagnostic/test counter: cold FNV-1a preimage searches in node_ref_bytes
bool node_ref_bytes(uint32_t node, uint8_t out[16]) {
    constexpr uint32_t P = 16777619u, Pinv = 0x359c449bu;  // FNV-1a's prime and its inverse modulo 2^32
    static_assert(P * Pinv == 1u, "the inverse of FNV-1a's prime");
    static constexpr uint8_t kPrefix[11] = {'k', 'i', 'l', 'n', '.', 's', 'k', 'i', 'l', 'l', '.'};
    static constexpr size_t kMaxCache = 4096;
    if (!node) return false;
    static std::mutex cache_mu;
    static std::unordered_map<uint32_t, std::optional<std::array<uint8_t, 16>>> cache;
    {
        std::lock_guard lock(cache_mu);
        if (const auto it = cache.find(node); it != cache.end()) {
            if (!it->second) return false;
            std::memcpy(out, it->second->data(), 16);
            return true;
        }
    }
    g_node_ref_searches.fetch_add(1, std::memory_order_relaxed);
    const uint32_t a = node * Pinv;  // the state before the last step, xor the last byte
    std::array<std::pair<uint32_t, uint8_t>, 256> before;  // (the state after byte 13 xor byte 14, byte 15), in order (no two equal)
    for (uint32_t x3 = 0; x3 < 256; ++x3) before[x3] = {(a ^ x3) * Pinv, static_cast<uint8_t>(x3)};
    std::sort(before.begin(), before.end());
    uint32_t prefix_hash = 2166136261u;
    for (const uint8_t b : kPrefix) prefix_hash = (prefix_hash ^ b) * P;
    std::optional<std::array<uint8_t, 16>> found;
    for (uint32_t c = 0; c < 256 && !found; ++c) {
        const uint32_t s = (prefix_hash ^ c) * P;
        for (uint32_t x0 = 0; x0 < 256 && !found; ++x0) {
            const uint32_t s0 = (s ^ x0) * P;
            for (uint32_t x1 = 0; x1 < 256; ++x1) {
                const uint32_t h14 = (s0 ^ x1) * P;
                auto it = std::lower_bound(before.begin(), before.end(), h14 >> 8, [](const auto& e, uint32_t k) { return (e.first >> 8) < k; });
                if (it == before.end() || (it->first >> 8) != (h14 >> 8)) continue;
                std::array<uint8_t, 16> cand{};
                std::memcpy(cand.data(), kPrefix, 11);
                cand[11] = static_cast<uint8_t>(c), cand[12] = static_cast<uint8_t>(x0), cand[13] = static_cast<uint8_t>(x1);
                cand[14] = static_cast<uint8_t>((h14 ^ it->first) & 0xff), cand[15] = it->second;
                if (fnv1a(cand.data(), 16) == node) {
                    found = cand;
                    break;
                }
            }
        }
    }
    {
        std::lock_guard lock(cache_mu);
        if (cache.size() >= kMaxCache) cache.clear();
        cache.emplace(node, found);
    }
    if (!found) return false;
    std::memcpy(out, found->data(), 16);
    return true;
}
// The 16 bytes of a reference leaf's value v (below: the bytes it is evaluated over), or false and why in Kiln words.
bool ref_leaf_game(const ListLeaf& lf, const Value& v, const uint8_t* below, uint8_t out[16], std::string* why, const std::string& name) {
    const std::string& reg = lf.spec.ref;
    if (v == ref_leaf_kiln(reg, below)) return std::memcpy(out, below, 16), true;  // nothing to change: the game's bytes stay
    if (v.kind == Value::None) {
        if (!lf.spec.optional) return *why = name + " names an entry (it cannot be cleared)", false;
        return std::memset(out, 0, 16), true;
    }
    const std::string text = v.kind == Value::Text ? v.t : v.text_of();
    if (!ref_by_hash(reg)) return ref_guid(reg, v, out) || (*why = text + " is no entry of " + reg + " in this world", false);
    uint32_t num = 0;
    std::string own;
    const bool raw = v.kind == Value::Text && v.t.rfind("#guid:", 0) == 0;
    if (raw) {
        if (!guid_parse(v.t.substr(6), out)) return *why = text + " is no reference", false;
        num = fnv1a(out, 16);
    } else if (v.kind == Value::Text) {
        if (auto it = g.in->nums.find(reg + "|" + v.t); it != g.in->nums.end()) num = it->second;
        if (auto it = g.in->ids.find(reg + "|" + v.t); it != g.in->ids.end()) own = it->second;
    }
    Entry node;
    if (!num || !gd_section_entry(gd_section_of(reg), std::string(), num, &node)) return *why = text + " is no node of this world's skill tree", false;
    if (raw) return true;
    uint8_t g16[16] = {};
    if (!own.empty() && guid_parse(own, g16) && fnv1a(g16, 16) == num) return std::memcpy(out, g16, 16), true;
    return node_ref_bytes(num, out) || (*why = text + ": Kiln has no reference for this node", false);
}

Value list_leaf_value(const GdValueSlot& s, const ListLeaf& lf, const uint8_t* bytes) {
    if (s.absent) return Value{};
    if (lf.row.conv == "ref") return ref_leaf_kiln(lf.spec.ref, bytes);
    return lf.row.conv == "flags" ? flags_kiln(s.f, &lf.row, lf.spec, bytes) : to_kiln(s.f, &lf.row, lf.spec, bytes);
}
// The whole list's value below band, the slot (mine_i, mine_k) taken from `below` (the value its own layer is evaluated over);
// absent configs stay null.
Value list_value(const std::vector<std::vector<GdValueSlot>>& slots, const std::vector<ListLeaf>& leaves, uint8_t band, size_t mine_i, size_t mine_k,
                 const uint8_t* below) {
    std::vector<Value> list;
    for (size_t i = 0; i < slots.size(); ++i) {
        std::vector<std::pair<std::string, Value>> el;
        for (size_t k = 0; k < leaves.size(); ++k) {
            const GdValueSlot& sk = slots[i][k];
            SlotBytes bytes{};
            if (!sk.absent) {
                if (i == mine_i && k == mine_k) std::memcpy(bytes.data(), below, sk.f.bytes);
                else below_band(band, sk.addr, sk.f.bytes, bytes.data());
            }
            el.emplace_back(leaves[k].name, list_leaf_value(sk, leaves[k], bytes.data()));
        }
        list.push_back(make_struct(std::move(el)));
    }
    return Value::of_list(std::move(list));
}
// Why this build's slots of an event list take no edit (a mapping this build broke; *member: its member), or "".
std::string list_slots_refusal(const std::vector<std::vector<GdValueSlot>>& slots, const std::vector<ListLeaf>& leaves, bool writing, std::string* member) {
    for (const auto& el : slots)
        for (size_t k = 0; k < leaves.size() && k < el.size(); ++k) {
            const GdValueSlot& s = el[k];
            const ListLeaf& lf = leaves[k];
            if (s.absent) continue;  // an edit of it is list_rows_refusal's; it has no slot of its own
            *member = lf.path;
            if (writing && !s.f.writable) return "the game's value of this field is not writable on this game build";
            if (lf.row.conv == "flags" && (s.f.enum_kind != KILN_CONTENT_FLAGS || !s.f.en)) return "the game's value of this field is not a bitmask on this game build";
            if (lf.row.conv == "impactConfig" && (s.f.ref || s.f.vt == KILN_CV_GUID || s.f.vt == KILN_CV_BOOL))
                return std::string("the game's value of this field is not a number on this game build") + kMappingUpdate;
            // attr-gear R4: a reference leaf is a 16-byte reference; a number or a bool is not one
            if (lf.row.conv == "ref" && (s.f.bytes != 16 || s.f.vt != KILN_CV_GUID))
                return std::string("the game's value of this field is not a reference on this game build") + kMappingUpdate;
            if ((lf.row.conv == "int" || lf.row.conv == "bool") && (s.f.ref || s.f.vt == KILN_CV_GUID || s.f.enum_kind != KILN_CONTENT_PLAIN))
                return std::string("the game's value of this field is not a ") + (lf.row.conv == "int" ? "number" : "bool") + " on this game build" + kMappingUpdate;
        }
    return {};
}
// Why one generation's rows of an event list cannot be written over its value below (`before`), or "": the ability keeps its
// events (no length change), and an event's absent config (only some events carry one) is neither named by a leaf edit nor
// given a value by a whole element or list. A whole element or list that leaves it out (or null) keeps the event without one,
// as the model composes it (review-abil).
std::string list_rows_refusal(const std::vector<ChainRow>& rows, const Value& before, const FieldSpec& spec, const std::string& reg,
                              const std::string& field, const std::vector<std::vector<GdValueSlot>>& slots, const std::vector<ListLeaf>& leaves) {
    const Value after = registry::evaluate(rows, before, spec);
    if (after.kind != Value::List || after.list.size() != before.list.size())
        return std::string("an ") + entry_word(reg) + " keeps its " + field + " (only their values change)";
    for (size_t i = 0; i < slots.size() && i < after.list.size(); ++i)
        for (size_t k = 0; k < leaves.size() && k < slots[i].size(); ++k) {
            if (!slots[i][k].absent) continue;
            const std::string& leaf = leaves[k].name;
            const bool named = std::any_of(rows.begin(), rows.end(), [&](const ChainRow& r) {
                return r.element.on && !r.element.leaf.empty() && list_leaf_edited(r, i, leaf);
            });
            const Value* given = after.list[i].leaf(leaf);
            if (named || (given && given->kind != Value::None))
                return field + "[" + std::to_string(i) + "]." + leaf + ": this event has no value of this field (only some events have one)";
        }
    return {};
}

// arsenals.attacks and abilities' event lists: structs whose leaves are the element rows ("attacks[].chance"); the list
// keeps its elements (none is added or removed live), each leaf a slot of its own.
uint64_t g_section_list_eval_runs = 0;  // diagnostic/test counter: full evaluate_binding runs performed by bind_section_list's LayerEval
void bind_section_list(const std::shared_ptr<Binding>& b, uint32_t section, const rmap::RegistryMap& rm, const std::vector<const ChainRow*>& rows) {
    const rmap::Row& row = *b->row;
    const bool variants = row.paths[0].ends_with("#*]");
    std::vector<ListLeaf> leaves;
    if (const std::string refusal = list_leaves(b->ref, rm, variants, &leaves); !refusal.empty()) return refuse(b->ref, rows, refusal);
    std::string why;
    auto all = std::make_shared<std::vector<std::vector<GdValueSlot>>>();
    if (variants) {
        const std::string& path = row.paths[0];
        const size_t open = path.rfind('[');
        std::vector<std::string> paths;
        for (const ListLeaf& lf : leaves) paths.push_back(lf.path);
        if (open == std::string::npos || !gd_variant_slots(section, b->entry, path.substr(0, open), path.substr(open + 1, path.size() - open - 4), paths, all.get(), &why)) {
            LOGD("registry (live): %s: %s", b->ref.text().c_str(), why.c_str());
            return refuse_mapping(b->ref, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, path);
        }
    } else {
        uint32_t n = 0;
        if (!gd_list_size(section, b->entry, row.paths[0], &n, &why)) {
            LOGD("registry (live): %s: %s", b->ref.text().c_str(), why.c_str());
            return refuse_mapping(b->ref, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, row.paths[0]);
        }
        all->assign(n, std::vector<GdValueSlot>(leaves.size()));
        for (uint32_t i = 0; i < n; ++i)
            for (size_t k = 0; k < leaves.size(); ++k)
                if (!section_slot(b, section, rows, row.paths[0] + "[" + std::to_string(i) + "]." + leaves[k].path, &(*all)[i][k])) return;
    }
    const std::shared_ptr<const std::vector<std::vector<GdValueSlot>>> slots = all;  // shared by every slot's layer, never copied per slot
    const auto leaf_list = std::make_shared<const std::vector<ListLeaf>>(leaves);
    // An empty event list has no slot whose evaluator could refuse a resize, so check a write's length before binding too, and
    // refuse an event's absent config the rows write before putting any of the entry's slots (list_rows_refusal). Other absent
    // configs do not block an edit. A plain read binds a placeholder row, not a list edit; its decoder below reads the slots
    // without evaluating that row. bind_section's timing overlap rule asks the same checks (a refused list edit takes no moment).
    const bool writing = !g.reading || g.initializing_entry;
    if (variants && writing)
        if (const std::string refusal = list_rows_refusal(b->rows, list_value(*slots, *leaf_list, b->band, SIZE_MAX, SIZE_MAX, nullptr),
                                                          b->spec, b->ref.registry, b->ref.field, *slots, leaves);
            !refusal.empty())
            return (void)fail(b, refusal);
    if (variants)
        if (std::string member, refusal = list_slots_refusal(*slots, leaves, writing, &member); !refusal.empty())
            return refuse_mapping(b->ref, rows, refusal, member);

    // Share section-list evaluation state and an epoch-validated result cache across all N*K bound slot lambdas,
    // turning a single flush from O((N*K)^2 * E) into O(N*K + E) (P2-2).
    struct SectionListEvalShared {
        std::shared_ptr<Binding> b;
        std::shared_ptr<const std::vector<std::vector<GdValueSlot>>> slots;
        std::shared_ptr<const std::vector<ListLeaf>> leaves;
        uint8_t band = 0;
        struct Cache {
            uint64_t epoch = 0;
            bool valid = false;
            bool ok = false;
            Value result;
            std::string why;
            std::vector<SlotBytes> inputs;  // N * K (zeroed for absent slots)
        } cache;

        Value build_list(const std::vector<SlotBytes>& inputs) const {
            const size_t n = slots->size();
            const size_t k_cnt = leaves->size();
            std::vector<Value> list;
            list.reserve(n);
            for (size_t i = 0; i < n; ++i) {
                std::vector<std::pair<std::string, Value>> el;
                el.reserve(k_cnt);
                for (size_t k = 0; k < k_cnt; ++k) {
                    const GdValueSlot& sk = (*slots)[i][k];
                    el.emplace_back((*leaves)[k].name, list_leaf_value(sk, (*leaves)[k], inputs[i * k_cnt + k].data()));
                }
                list.push_back(make_struct(std::move(el)));
            }
            return Value::of_list(std::move(list));
        }

        // Caller must hold store_mutex() across eval_for() and use of the returned pointer.
        const Value* eval_for(size_t i, size_t k, const uint8_t* below, Value* local_out, std::string* why) {
            const size_t n = slots->size();
            const size_t k_cnt = leaves->size();
            const GdValueSlot& mine = (*slots)[i][k];
            const uint64_t cur_epoch = store_eval_epoch();
            if (cache.valid && cache.epoch == cur_epoch &&
                std::memcmp(below, cache.inputs[i * k_cnt + k].data(), mine.f.bytes) == 0) {
                if (!cache.ok) {
                    if (why) *why = cache.why;
                    return nullptr;
                }
                return &cache.result;
            }
            std::vector<SlotBytes> cur_inputs(n * k_cnt);
            for (size_t j = 0; j < n; ++j)
                for (size_t l = 0; l < k_cnt; ++l) {
                    const GdValueSlot& sk = (*slots)[j][l];
                    if (!sk.absent) below_band(band, sk.addr, sk.f.bytes, cur_inputs[j * k_cnt + l].data());
                }
            const bool synthetic = std::memcmp(below, cur_inputs[i * k_cnt + k].data(), mine.f.bytes) != 0;
            if (synthetic) std::memcpy(cur_inputs[i * k_cnt + k].data(), below, mine.f.bytes);
            const Value before = build_list(cur_inputs);
            Value v;
            std::string eval_why;
            ++g_section_list_eval_runs;
            bool ok = evaluate_binding(b, before, &v, &eval_why);
            if (ok && (v.kind != Value::List || v.list.size() != before.list.size())) {
                eval_why = std::string("an ") + entry_word(b->ref.registry) + " keeps its " + b->ref.field + " (only their values change)";
                ok = fail(b, eval_why);
            }
            if (synthetic || store_eval_epoch() != cur_epoch) {
                if (!ok) {
                    if (why) *why = eval_why;
                    return nullptr;
                }
                *local_out = std::move(v);
                return local_out;
            }
            cache.epoch = cur_epoch;
            cache.valid = true;
            cache.ok = ok;
            cache.why = eval_why;
            cache.inputs = std::move(cur_inputs);
            if (!ok) {
                cache.result = Value{};
                if (why) *why = cache.why;
                return nullptr;
            }
            cache.result = std::move(v);
            return &cache.result;
        }
    };
    auto shared = std::make_shared<SectionListEvalShared>();
    shared->b = b;
    shared->slots = slots;
    shared->leaves = leaf_list;
    shared->band = b->band;

    for (size_t i = 0; i < slots->size(); ++i)
        for (size_t k = 0; k < leaves.size(); ++k) {
            const GdValueSlot& s = (*slots)[i][k];
            const ListLeaf lf = leaves[k];
            // In event lists, an untouched leaf has no layer: another field (timing.<kind>) can own its time in either band.
            if (s.absent || (variants && std::none_of(b->rows.begin(), b->rows.end(), [&](const ChainRow& r) { return list_leaf_edited(r, i, lf.name); }))) continue;
            LayerEval ev = [shared, i, k, s, lf](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
                std::unique_lock<StoreMutex> lock(store_mutex(), std::defer_lock);
                if (!store_locked_here()) lock.lock();
                std::string local_why;
                std::string* w = why ? why : &local_why;
                Value local;
                const Value* v = shared->eval_for(i, k, below, &local, w);
                if (!v) return false;
                const Value* x = v->list[i].leaf(lf.name);
                // a whole element or list names only the leaves it holds (review-abil): a leaf it leaves out (or nulls, but for a
                // reference, where null is none) keeps the event's value (attr-gear R4: a 0.1.3 element of releases, {"time": 0.8},
                // keeps the release's chance, count and skills)
                if (!x || (x->kind == Value::None && lf.row.conv != "ref")) return std::memcpy(out, below, s.f.bytes), true;
                const std::string name = kiln_field_name(shared->b->ref) + "[" + std::to_string(i) + "]." + lf.name;
                if (lf.row.conv == "impactConfig" && s.f.vt == KILN_CV_INT && x->numeric() && std::isfinite(x->as_double()) && std::trunc(x->as_double()) != x->as_double())
                    return fail(shared->b, *w = std::string(kNotExact) + name + " of " + shared->b->ref.id + " is a whole number on this build; " + x->text_of() + " was not written");
                if (!in_range(lf.spec, *x, w)) return fail(shared->b, *w);
                const bool ok = lf.row.conv == "flags" ? flags_game(s.f, &lf.row, lf.spec, *x, below, out, w, name)
                    : lf.row.conv == "ref" ? ref_leaf_game(lf, *x, below, out, w, name)  // attr-gear R4: a skill node's reference
                    : to_game(s.f, &lf.row, lf.spec, *x, out, w, name);
                return ok || fail(shared->b, *w);
            };
            if (!put_at(b, s.kind, s.id, s.field, static_cast<int32_t>(i), s.addr, s.f.bytes, std::move(ev))) return (void)fail(b, "an element is not readable");
        }
    std::vector<LiveSlot> live;
    for (const auto& el : *slots)
        for (const GdValueSlot& s : el) if (!s.absent) live.push_back({s.addr, s.f.bytes});
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, std::move(live),
        [slots, leaf_list](const std::vector<SlotBytes>& bytes, std::vector<double>*) -> std::optional<Value> {
            std::vector<Value> list;
            size_t at = 0;
            for (const auto& el : *slots) {
                std::vector<std::pair<std::string, Value>> values;
                for (size_t k = 0; k < el.size(); ++k)
                    values.emplace_back((*leaf_list)[k].name, el[k].absent ? Value{} : list_leaf_value(el[k], (*leaf_list)[k], bytes[at++].data()));
                list.push_back(make_struct(std::move(values)));
            }
            return Value::of_list(std::move(list));
        }});
}

// eventTime (abilities.timing.*): the unclaimed events of the original first moment move together. An event with its own
// list time edit is left out by bind_section; the first remaining event anchors the value, evaluated over below_band.
void bind_event_time(const std::shared_ptr<Binding>& b, const std::vector<GdValueSlot>& slots) {
    const Field fa = slots[0].f;
    const uintptr_t anchor = slots[0].addr;
    for (size_t i = 0; i < slots.size(); ++i) {
        const GdValueSlot s = slots[i];
        LayerEval ev = [b, fa, anchor, s, i](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
            uint8_t under_b[kSlotBytes] = {};
            if (i == 0) std::memcpy(under_b, below, fa.bytes);
            else if (!below_band(b->band, anchor, fa.bytes, under_b)) return fail(b, *why = "the ability's first such moment is not readable");
            const Value under = to_kiln(fa, nullptr, b->spec, under_b);
            Value v;
            if (!evaluate_binding(b, under, &v, why)) return false;
            if (!in_range(b->spec, v, why) || !to_game(s.f, nullptr, b->spec, v, out, why, kiln_field_name(b->ref))) return fail(b, *why);
            return true;
        };
        if (!put_at(b, s.kind, s.id, s.field, -1, s.addr, s.f.bytes, std::move(ev))) return (void)fail(b, "the field is not readable");
    }
    // every event of the moment is the field's slot (the first is its value): a failed write or another writer on any of them is
    // this field's and its change's (P17, P44), named by the Kiln field (P32), and the later-writes look watches them all
    std::vector<LiveSlot> all;
    for (const GdValueSlot& s : slots) all.push_back({s.addr, s.f.bytes});
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, std::move(all),
        [b, fa](const std::vector<SlotBytes>& bytes, std::vector<double>*) -> std::optional<Value> { return to_kiln(fa, nullptr, b->spec, bytes[0].data()); }});
}

// One field of a gamedata-section registry's entry: the entry by its GUID in this world, then the row's conversion.
constexpr uint32_t kGdSkillsKind = 16 + KILN_GD_SKILLS;  // gamedata.h: GD_KIND_BASE + the section, a skills slot's store kind
// ---- skills.links of a node in the world's tree (G6b): a link taken away is live, a link added waits for the start's tree ----
// The world's tree as kiln.gamedata holds it (content.h gd_skill_lists): each node's two lists of link ids; the nodes linked with
// a node are those that share a link id with it, one in each direction's list (the base model reads links the same way). Owner
// decision: a link may be taken away live only where every node the world's tree reaches from a root is still reached without
// it (a character in a save with a node cut off would get the game's free reset of the whole tree at the next join); taking it
// away writes both nodes' lists without its id (one evaluated layer per list header, whichever binding puts it first, over the
// ids every binding of this pass takes away). A link added between two nodes goes into the tree kiln.skills builds when the game
// starts (registry_entries.cpp registry_skill_links): an addition this world's tree does not have yet is RestartRequired.
struct LinkGraph {
    std::vector<SkillNodeLists> nodes;
    std::map<uint32_t, size_t> index;                 // node id -> nodes[]
    std::vector<std::vector<uint32_t>> in, out;       // each node's lists below the registry band
    std::map<uint32_t, std::vector<size_t>> sources;  // link id -> the nodes it leaves (in their outgoing lists)
    std::map<uint32_t, std::vector<size_t>> targets;  // link id -> the nodes it enters (in their incoming lists)
};
bool link_list(uintptr_t header, const uint8_t* hb, std::vector<uint32_t>* out) {
    out->clear();
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, hb, 4), std::memcpy(&n, hb + 4, 4);
    if (n > 4096) return false;
    for (uint32_t k = 0; k < n; ++k) {
        uint32_t id = 0;
        if (!rdv(header + static_cast<intptr_t>(rel) + k * 4, id)) return false;
        out->push_back(id);
    }
    return true;
}
bool link_graph(LinkGraph* gr, std::string* why) {
    if (!gd_skill_lists || !gd_skill_lists(&gr->nodes, why)) {
        if (why->empty()) *why = "the world's skill tree is not readable on this build (kiln.gamedata's skills section)";
        return false;
    }
    gr->in.resize(gr->nodes.size()), gr->out.resize(gr->nodes.size());
    for (size_t i = 0; i < gr->nodes.size(); ++i) {
        gr->index[gr->nodes[i].id] = i;
        for (int which = 0; which < 2; ++which) {
            const uintptr_t h = which ? gr->nodes[i].out : gr->nodes[i].in;
            uint8_t hb[8] = {};
            if (!below_band(0, h, 8, hb) || !link_list(h, hb, which ? &gr->out[i] : &gr->in[i]))
                return *why = "a skill node's links are not readable", false;
        }
        for (uint32_t id : gr->out[i]) gr->sources[id].push_back(i);
        for (uint32_t id : gr->in[i]) gr->targets[id].push_back(i);
    }
    return true;
}
// The nodes linked with node i (index order), leaving out the link ids in `gone`; ids: the link ids between i and each.
std::map<size_t, std::set<uint32_t>> link_neighbours(const LinkGraph& gr, size_t i, const std::set<uint32_t>& gone) {
    std::map<size_t, std::set<uint32_t>> nb;
    for (uint32_t id : gr.in[i])
        if (!gone.count(id))
            if (auto s = gr.sources.find(id); s != gr.sources.end())
                for (size_t o : s->second) if (o != i) nb[o].insert(id);
    for (uint32_t id : gr.out[i])
        if (!gone.count(id))
            if (auto t = gr.targets.find(id); t != gr.targets.end())
                for (size_t o : t->second) if (o != i) nb[o].insert(id);
    return nb;
}
std::set<size_t> link_reach(const LinkGraph& gr, const std::set<uint32_t>& gone) {
    std::set<size_t> seen;
    std::vector<size_t> todo;
    for (size_t i = 0; i < gr.nodes.size(); ++i)
        if (gr.nodes[i].root) seen.insert(i), todo.push_back(i);
    while (!todo.empty()) {
        const size_t i = todo.back();
        todo.pop_back();
        for (const auto& [o, ids] : link_neighbours(gr, i, gone))
            if (seen.insert(o).second) todo.push_back(o);
    }
    return seen;
}
std::string node_names(const LinkGraph& gr, const std::set<size_t>& nodes) {
    std::string s;
    size_t k = 0;
    for (size_t i : nodes) {
        if (k++ == 3) return s + " and " + std::to_string(nodes.size() - 3) + " more";
        s += (s.empty() ? "" : ", ") + id_value("skills", gr.nodes[i].id).t;
    }
    return s;
}
Value link_value(const LinkGraph& gr, const std::map<size_t, std::set<uint32_t>>& nb) {
    std::vector<Value> ids;
    for (const auto& [o, _] : nb) ids.push_back(id_value("skills", gr.nodes[o].id));
    return Value::of_list(std::move(ids));
}
// One list header's layer: the list below without the ids this pass takes away (g.link_drops), a copy in near memory (cached:
// the same list below and the same ids give the same memory, never freed)
LayerEval link_list_eval(uintptr_t h) {
    return [h](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        std::vector<uint32_t> ids, kept;
        if (!link_list(h, below, &ids)) return *why = "a skill node's links are not readable", false;
        const auto drop = g.link_drops.find(h);
        for (uint32_t id : ids)
            if (drop == g.link_drops.end() || !drop->second.count(id)) kept.push_back(id);
        if (kept.size() == ids.size()) return std::memcpy(out, below, 8), true;
        auto& c = g.link_copies[h];
        if (c.have && std::memcmp(c.below, below, 8) == 0 && c.kept == kept) return std::memcpy(out, c.hb, 8), true;
        uint8_t hb[8] = {};
        const uint32_t n = static_cast<uint32_t>(kept.size());
        if (n) {
            auto* p = static_cast<uint8_t*>(near_alloc(h, n * 4));
            gd::note_moved_list(reinterpret_cast<uintptr_t>(p), size_t(n) * 4, h);
            const int64_t rel = p ? reinterpret_cast<intptr_t>(p) - static_cast<intptr_t>(h) : 0;
            if (!p || rel < INT32_MIN || rel > INT32_MAX) return *why = "no memory near the skill tree for a node's links", false;
            std::memcpy(p, kept.data(), n * 4);
            const int32_t r32 = static_cast<int32_t>(rel);
            std::memcpy(hb, &r32, 4);
        }
        std::memcpy(hb + 4, &n, 4);
        c.have = true, std::memcpy(c.below, below, 8), c.kept = kept, std::memcpy(c.hb, hb, 8);
        std::memcpy(out, hb, 8);
        return true;
    };
}
void bind_links(const std::shared_ptr<Binding>& b, const registry::FieldRef& fr) {
    if (g.standin_mode) return (void)fail(b, "a replayed package does not change the skill tree's links");
    LinkGraph gr;
    std::string why;
    if (!link_graph(&gr, &why)) return (void)fail(b, why);
    const auto me = gr.index.find(b->entry.id);
    if (me == gr.index.end()) return (void)fail(b, "the node is not in this world's skill tree");
    const size_t i = me->second;
    const auto now = link_neighbours(gr, i, {});
    // what the node is linked with, from its two lists' bytes (each link id's other end as the tree has it): the report's reader
    std::map<uint32_t, std::vector<uint32_t>> ends;  // link id -> the other nodes holding it
    for (const auto& [o, ids] : now)
        for (uint32_t id : ids) ends[id].push_back(gr.nodes[o].id);
    const SkillNodeLists mine = gr.nodes[i];
    auto track = [&] {
        fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{mine.in, 8}, {mine.out, 8}},
            [mine, ends, order = gr.index](const std::vector<SlotBytes>& bytes, std::vector<double>*) -> std::optional<Value> {
                std::set<std::pair<size_t, uint32_t>> nb;  // (index order, node id)
                for (int which = 0; which < 2; ++which) {
                    std::vector<uint32_t> ids;
                    if (!link_list(which ? mine.out : mine.in, bytes[which].data(), &ids)) return std::nullopt;
                    for (uint32_t id : ids)
                        if (const auto e = ends.find(id); e != ends.end())
                            for (uint32_t o : e->second) nb.insert({order.at(o), o});
                }
                std::vector<Value> list;
                for (const auto& [_, o] : nb) list.push_back(id_value("skills", o));
                return Value::of_list(std::move(list));
            }});
    };
    // an added node's links given at its add are its definition (kiln.skills built them; a node past the caps holds them in its own
    // lists only): nothing to write, whatever the lists show
    const bool added_node = std::find(g.in->result.added.begin(), g.in->result.added.end(), registry::EntryRef{fr.registry, fr.id}) != g.in->result.added.end();
    if (added_node && std::all_of(b->rows.begin(), b->rows.end(), [](const ChainRow& r) { return r.stage == registry::Stage::Add; })) return track();
    const Value below = link_value(gr, now);
    // What `rows` make of the node's links: the nodes they take away from it (false + *why: refused, an added link RestartRequired)
    auto judge = [&](const std::vector<ChainRow>& rows, std::set<size_t>* removed, std::string* why) {
        Value v;
        if (!registry::evaluate(rows, below, b->spec, &v, why)) return false;
        if (v.kind != Value::List) return *why = "skills.links is a list of nodes", false;
        std::set<size_t> want;
        for (const Value& x : v.list) {
            uint32_t num = 0;
            if (!id_num("skills", x, &num) || !gr.index.count(num)) return *why = "skills.links: " + x.text_of() + " is no node of this world's skill tree", false;
            if (num == mine.id) return *why = "skills.links: a node is not linked with itself", false;
            want.insert(gr.index.at(num));
        }
        std::set<size_t> added;
        for (size_t o : want) if (!now.count(o)) added.insert(o);
        if (!added.empty())
            return *why = "RestartRequired: skills.links of " + fr.id + ": a link added between two nodes goes into the skill tree when the game starts "
                          "(kiln.skills builds it); " + node_names(gr, added) + (added.size() == 1 ? " is" : " are") + " not linked with it in this world's tree",
                   false;
        removed->clear();
        for (const auto& [o, _] : now) if (!want.count(o)) removed->insert(o);
        return true;
    };
    std::set<size_t> removed;
    std::set<uint32_t> drop;  // the link ids the kept rows take away
    if (g.reading) {  // a read: every row at once, nothing judged against saves
        Value v;
        std::string why;
        if (!evaluate_binding(b, below, &v, &why)) return;
        if (v.kind != Value::List) return track();  // a read's placeholder row: the value as it is
        if (!judge(b->rows, &removed, &why)) return (void)fail(b, why);
        return track();
    }
    // review-gate-g6b: one row at a time, in chain order (each over the rows kept before it): a row refused (its added link waits for
    // the start, or its removal cuts a node off every root) is refused and named alone; the others' removals apply
    std::vector<ChainRow> kept;
    for (const ChainRow& r : b->rows) {
        std::vector<ChainRow> trial = kept;
        trial.push_back(r);
        std::set<size_t> rem;
        std::string why;
        if (!judge(trial, &rem, &why)) {
            refuse_rows(b->ref, r.mod, r.source, r.stage, r.n, why);
            continue;
        }
        std::set<uint32_t> d;
        for (size_t o : rem) d.insert(now.at(o).begin(), now.at(o).end());
        if (!g.planning && !rem.empty()) {
            std::set<uint32_t> after = g.link_removed;
            after.insert(d.begin(), d.end());
            const std::set<size_t> before_reach = link_reach(gr, g.link_removed), after_reach = link_reach(gr, after);
            std::set<size_t> cut;
            for (size_t k : before_reach) if (!after_reach.count(k)) cut.insert(k);
            if (!cut.empty()) {
                std::set<size_t> its;  // what this row takes away
                for (size_t o : rem) if (!removed.count(o)) its.insert(o);
                refuse_rows(b->ref, r.mod, r.source, r.stage, r.n,
                            "saves: skills.links of " + fr.id + ": taking away its link with " + node_names(gr, its.empty() ? rem : its) + " cuts " +
                                node_names(gr, cut) + " off every root of the skill tree: a character in a save with " + (cut.size() == 1 ? "it" : "one of them") +
                                " unlocked would get the game's free reset of the whole tree at the next join; this edit was not applied");
                continue;
            }
        }
        kept.push_back(r);
        removed = std::move(rem), drop = std::move(d);
    }
    if (removed.empty()) return track();
    b->rows = std::move(kept);  // the layers are the kept rows' (their last mod names them)
    if (g.planning) {  // its layers read every binding's removals: the turn lands the classic way, which binds it again
        g.planning->dependent = true;
        return track();
    }
    g.link_removed.insert(drop.begin(), drop.end());
    std::vector<size_t> lists = {i};
    lists.insert(lists.end(), removed.begin(), removed.end());
    for (size_t o : lists)
        for (int which = 0; which < 2; ++which) {
            const uintptr_t h = which ? gr.nodes[o].out : gr.nodes[o].in;
            const auto& ids = which ? gr.out[o] : gr.in[o];
            for (uint32_t id : ids) if (drop.count(id)) g.link_drops[h].insert(id);
            if (!g.link_drops.count(h) || !g.link_layered.insert(h).second) continue;
            if (!put_at(b, kGdSkillsKind, gr.nodes[o].id, -1, which, h, 8, link_list_eval(h)))
                return (void)fail(b, "a skill node's links are not writable");
        }
    track();
}

void bind_base_stock(const std::shared_ptr<Binding>& b, const std::vector<const ChainRow*>& rows, uint32_t section);
bool base_stock_overlay_only(const std::shared_ptr<Binding>& b, const std::vector<const ChainRow*>& rows, uint32_t section,
                             const std::string& path);
void bind_visibility_range(const std::shared_ptr<Binding>& b, const std::string& guid_str);
void bind_catch_count(const std::shared_ptr<Binding>& b, const std::string& guid_str);
void bind_section(const std::shared_ptr<Binding>& b, const registry::FieldRef& fr, const registry::FieldOutcome& fo,
             const std::vector<const ChainRow*>& rows, bool raw, uint32_t section) {
    // by its GUID; an element entry without one (a skill node of the skill tree's array) by its 32-bit id
    std::string guid;
    uint32_t num = 0;
    if (auto it = g.in->ids.find(fr.registry + "|" + fr.id); it != g.in->ids.end()) guid = lower(it->second);
    if (auto it = g.in->nums.find(fr.registry + "|" + fr.id); it != g.in->nums.end()) num = it->second;
    if ((guid.empty() && !num) || !gd_section_entry(section, guid, num, &b->entry)) return refuse(fr, rows, "the entry is not in this world");
    GdValueSlot s;
    if (raw) {  // the Advanced tier: a member path below the entry's root, as kiln.gamedata names it
        if (!section_slot(b, section, rows, fr.field.substr(4), &s)) return;
        if (!s.f.writable && (!g.reading || g.initializing_entry)) return refuse(fr, rows, "the member " + fo.raw + " is not a writable member on this game build");
        return bind_section_scalar(b, s);
    }
    std::string reason;
    const std::string mapped = registry::generic_path(fr.field);  // a raw map key (dev.32 R2d): its map's row
    if (g.in->regmap->mapping(fr.registry, mapped, &reason) != rmap::Mapping::Mapped) return refuse(fr, rows, reason);
    const auto rm = g.in->regmap->registries.find(fr.registry);
    if (rm == g.in->regmap->registries.end()) return refuse(fr, rows, "no regmap rows for this registry");
    const auto row = rm->second.rows.find(mapped);
    if (row == rm->second.rows.end()) return refuse(fr, rows, "no regmap row");
    b->row = row->second;
    const rmap::Row& rw = row->second;
    if (rmap::is_live_overlay(rw)) return bind_base_stock(b, rows, section);  // cstock-live step 2: storage.craftingStock after the start
    if (rw.backend != rmap::Backend::Live) return refuse(fr, rows, "this field has no live back-end on this game build");
    if (rw.conv == "visibilityRange" && section == KILN_GD_TEMPLATES) return bind_visibility_range(b, guid);
    if (rw.conv == "fishingCatchCount" && section == KILN_GD_TEMPLATES) return bind_catch_count(b, guid);
    const std::string member0 = rw.paths.empty() ? std::string("?") : rw.paths[0];
    if (rw.paths.empty()) return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, member0);
    if (rw.conv == "nodeLinks") return bind_links(b, fr);  // G6b: skills.links
    if (rw.conv == "configMap") {
        // dev.32 R2d (buffs.configs): one key of the raw map, by the key's kind on this entry (b->spec): its config by id below
        // the configurations, as impacts.pushBack's; a number of whole-number storage refuses a fraction (not_exact), an enum
        // config takes the game's value names (the row maps none)
        std::string map, key;
        if (!registry::map_key_of(fr.field, &map, &key)) return refuse(fr, rows, "a raw map is edited one key at a time");
        if (!section_slot(b, section, rows, rw.paths[0] + "." + key, &s)) return;
        if (s.f.ref || s.f.vt == KILN_CV_GUID) return refuse(fr, rows, "this config is a reference: the raw map reads it, never writes it");
        // review of R2d: in this world the key can be a named field's place the base did not name (a data pack switched the buff's
        // program or gave it another amount); where that field has registry writers too, the two would write one config: the named
        // field (the stable tier) writes it, the key's own edits are refused, named
        if (!g.reading)
            if (const std::string named = live_named_field(fr.registry, section, b->entry, key); !named.empty())
                if (const auto nf = g.in->result.fields.find({fr.registry, fr.id, named}); nf != g.in->result.fields.end() && !registry_rows(nf->second).empty())
                    return refuse(fr, rows, fr.field + " is " + fr.registry + "." + named + " on this " + entry_word(fr.registry) + " in this world (its program or configs " +
                                                "changed below the registry, a data pack's), which is edited too: this raw edit was not applied");
        if (b->spec.type == registry::FieldType::Enum) {
            if (s.f.enum_kind != KILN_CONTENT_ENUM || !s.f.en)
                return refuse_mapping(fr, rows, std::string("the game's value of this config is not an enum on this game build") + kMappingUpdate, member0);
            return bind_section_scalar(b, s);
        }
        if (b->spec.type == registry::FieldType::Bool) return bind_section_scalar(b, s);
        return bind_section_impact(b, s);
    }
    // dev.32 round 3 (G7): one bit of a bitmask (creatures.tameable) and one reference (creatures.favoriteBait), live
    if (rw.conv == "flag") {
        if (!section_slot(b, section, rows, rw.paths[0], &s)) return;
        if (s.f.enum_kind != KILN_CONTENT_FLAGS || !s.f.en)
            return refuse_mapping(fr, rows, std::string("the game's value of this field is not a bitmask on this game build") + kMappingUpdate, member0);
        if (!s.f.writable && (!g.reading || g.initializing_entry)) return refuse_mapping(fr, rows, "the game's value of this field is read-only on this game build", member0);
        GdValueSlot need;
        bool has_need = false;
        std::string need_why;
        if (fr.registry == "creatures" && fr.field == "tameable") {
            std::string w;
            has_need = gd_value_slot(section, b->entry, "Wildlife.tamingPetInteractionSequence", &need, &w);
            need_why = "the game cannot tame it: its template has no pet interaction sequence (and no farm-animal component), so the "
                       "game never offers the petting that counts a taming step nor makes it a farm animal; tameable stays false";
            if (!has_need && (!g.reading || g.initializing_entry))
                return refuse_mapping(fr, rows, "the pet interaction sequence a tameable animal needs is missing on this game build", member0);
        }
        return bind_flag(b, s.kind, s.id, s.field, s.addr, s.f, has_need ? need.addr : 0, has_need ? &need.f : nullptr, need_why);
    }
    if (rw.conv == "ref" && rw.paths.size() == 1 && !b->spec.ref.empty()) {
        if (!section_slot(b, section, rows, rw.paths[0], &s)) return;
        if (s.f.bytes != 16 || !(s.f.ref || s.f.vt == KILN_CV_GUID))
            return refuse_mapping(fr, rows, std::string("the game's value of this field is not a 16-byte reference on this game build") + kMappingUpdate, member0);
        if (!s.f.writable && (!g.reading || g.initializing_entry)) return refuse_mapping(fr, rows, "the game's value of this field is read-only on this game build", member0);
        return bind_ref(b, s.kind, s.id, s.field, s.addr, s.f,
                        fr.registry == "creatures" && fr.field == "favoriteBait" ? &bait_check
                        : fr.registry == "fishing" && fr.field == "spawnTable"   ? &spawn_table_check
                                                                                 : nullptr);
    }
    if (rw.conv == "int" || rw.conv == "float" || rw.conv == "bool" || rw.conv == "time" || rw.conv == "enum") {
        if (base_stock_overlay_only(b, rows, section, rw.paths[0])) return;  // cstock-live step 2: storage.areaDeposit
        if (!section_slot(b, section, rows, rw.paths[0], &s)) return;
        if (s.f.ref || s.f.vt == KILN_CV_GUID)  // a GUID or a reference is no plain value: a mapping this build broke
            return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build: it is not a plain value there") + kMappingUpdate, member0);
        if (rw.conv == "enum" && (s.f.enum_kind != KILN_CONTENT_ENUM || !s.f.en))
            return refuse_mapping(fr, rows, std::string("the game's value of this field is not an enum on this game build") + kMappingUpdate, member0);
        return bind_section_scalar(b, s);
    }
    if (rw.conv == "impactConfig" && !g.reading && std::any_of(rows.begin(), rows.end(), [](const ChainRow* r) { return !r->raw_map.empty(); })) {
        // review of R2d: a row that named this field by a raw map key (composed into its chain because the base, from the game's own
        // records, says the key is its place) must still name its place in this world; a data pack that switched the entry's program
        // or gave it another amount moved the field, and the raw edit would land on another config: the field is refused for this
        // entry, named (never a guess)
        const std::string here = live_named_key(section, b->entry, rw);
        for (const ChainRow* r : rows) {
            std::string map, key;
            if (r->raw_map.empty() || !registry::map_key_of(r->raw_map, &map, &key) || key == here) continue;
            return refuse(fr, rows, r->raw_map + " (" + r->mod + "'s raw edit) is not " + fr.registry + "." + fr.field + " on this " + entry_word(fr.registry) +
                                        " in this world (its program or configs changed below the registry, a data pack's" +
                                        (here.empty() ? std::string(")") : "; it is at " + map + "." + here + " now)") + ": this edit was not applied");
        }
    }
    if (rw.conv == "impactConfig" && rw.config == registry::model::kProgramConfig) {
        // dev.32 round 2 (buffs.tick.interval): the config the entry's Impact program reads the value from (regmap "programs", by the
        // program's GUID as the record holds it now); a program Kiln does not map, or a record without that config (its program's
        // own default applies), has no value of the field: that entry alone is refused, and a read of it is null as its base reads it
        GdValueSlot ps;
        std::string why;
        uint8_t prog[16] = {};
        if (rw.paths.size() != 2 || !gd_value_slot(section, b->entry, rw.paths[1], &ps, &why) || ps.f.bytes != 16 || !rd(ps.addr, prog, 16)) {
            LOGD("registry (live): %s: %s (regmap path %s)", fr.text().c_str(), why.c_str(), rw.paths.size() > 1 ? rw.paths[1].c_str() : "?");
            return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, member0);
        }
        const auto it = rw.programs.find(guid_text(prog));
        if (it == rw.programs.end()) {
            LOGD("registry (live): %s: its program %s is not one Kiln's mapping names", fr.text().c_str(), guid_text(prog).c_str());
            if (g.reading) g.read_absent = true;
            return refuse(fr, rows, std::string("this ") + entry_word(fr.registry) + " has no value of this field (only some " + fr.registry + " have one)");
        }
        if (!section_slot(b, section, rows, rw.paths[0] + "." + it->second, &s)) return;
        return bind_section_impact(b, s);
    }
    if (rw.conv == "impactConfig" && rw.config.rfind("0x", 0) == 0 && rw.config.find('.') == std::string::npos) {
        // dev.32 round 2 (impacts.pushBack): a config by its id below the row's configurations; an entry that does not carry it
        // (its program's default applies) has no value of the field. An enum config's value binds as an enum (the row's values).
        // TM2: a config's member ("0x<id>.<member>", R3c's skills.amountPerLevel) is the branch below's, which tells a config
        // without the member (this entry has none) from a mapping this build broke; here such a node was refused as a broken mapping
        if (!section_slot(b, section, rows, rw.paths[0] + "." + rw.config, &s)) return;
        if (b->spec.type == registry::FieldType::Enum) {
            if (s.f.enum_kind != KILN_CONTENT_ENUM || !s.f.en)
                return refuse_mapping(fr, rows, std::string("the game's value of this field is not an enum on this game build") + kMappingUpdate, member0);
            return bind_section_scalar(b, s);
        }
        if (s.f.ref || s.f.vt == KILN_CV_GUID || s.f.vt == KILN_CV_BOOL)  // R3c: a reference, a GUID or a bool is no amount
            return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build: it is not a number there") + kMappingUpdate, member0);
        return bind_section_impact(b, s);
    }
    if (rw.conv == "impactConfig" && rw.config == registry::model::kShownConfig) {
        std::string path, why;
        if (!gd_shown_config(section, b->entry, rw.paths[0], &path, &why)) {
            LOGD("registry (live): %s: %s (regmap path %s)", fr.text().c_str(), why.c_str(), member0.c_str());
            if (why == "none" && g.reading) g.read_absent = true;
            if (why == "none" || why == "several")
                return refuse(fr, rows, std::string("this ") + entry_word(fr.registry) + (why == "none" ? " has no value" : " has more than one value Kiln could mean"));
            return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, member0);
        }
        if (!section_slot(b, section, rows, path, &s)) return;
        return bind_section_impact(b, s);
    }
    if (rw.conv == "impactConfig" && !rw.config.empty()) {
        // dev.32 R3c, skills.amount / amountPerLevel: a named config of the entry (its value, or ".scaleFactor": a scaled one's
        // growth). A node without the config, or with a config that has no such member (a simple config has no growth), has no
        // value of the field: it alone is refused, and a read of it is null, as the base reads it
        const std::string cfg = config_path(rw.config);
        const size_t dot = cfg.find('.');
        auto absent = [&](const std::string& why) {
            LOGD("registry (live): %s: %s (regmap path %s.%s)", fr.text().c_str(), why.c_str(), member0.c_str(), cfg.c_str());
            if (g.reading) g.read_absent = true;
            return refuse(fr, rows, std::string("this ") + entry_word(fr.registry) + " has no value of this field (only some " + entries_word(fr.registry) + " have one)");
        };
        if (dot != std::string::npos) {
            GdValueSlot own, sub;
            std::string why;
            if (!gd_value_slot(section, b->entry, rw.paths[0] + "." + cfg.substr(0, dot), &own, &why)) {
                if (own.absent) return absent(why);
                return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, member0);
            }
            if (!gd_value_slot(section, b->entry, rw.paths[0] + "." + cfg, &sub, &why)) return absent(why);  // a config without the member
        }
        if (!section_slot(b, section, rows, rw.paths[0] + "." + cfg, &s)) return;
        if (s.f.ref || s.f.vt == KILN_CV_GUID || s.f.vt == KILN_CV_BOOL)  // a reference, a GUID or a bool is no amount: a mapping this build broke
            return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build: it is not a number there") + kMappingUpdate, member0);
        return bind_section_impact(b, s);
    }
    if (rw.conv == "list") {
        if (section == KILN_GD_BALANCE && b->spec.element != FieldType::Struct) return bind_section_scalar_list(b, section, rows);
        return bind_section_list(b, section, rm->second, rows);
    }
    if (rw.conv == "eventTime") {  // abilities.timing.*: the first event of a kind and every event of that kind at its moment
        std::vector<GdValueSlot> slots;
        std::string why;
        if (!gd_event_slots(section, b->entry, rw.paths[0], &slots, &why)) {
            LOGD("registry (live): %s: %s (regmap path %s)", fr.text().c_str(), why.c_str(), member0.c_str());
            if (why == "none") {  // this ability has no such event: it alone is refused, and a read of it is null as its base reads it
                if (g.reading) g.read_absent = true;
                return refuse(fr, rows, std::string("this ") + entry_word(fr.registry) + " has no such moment on this game build");
            }
            return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, member0);
        }
        // An event whose own time a generation's list rows write is taken out of this moment, regardless of generation or mod
        // order. Rows the list binder refuses whole (a length change, an event's absent config they write, a mapping this build
        // broke) write no event time and take none: another mod's refused list edit never takes this moment away (review-abil).
        const std::string& path = rw.paths[0];
        const size_t hash = path.rfind("#0].time"), open = path.rfind('[');
        if (hash != std::string::npos && open != std::string::npos && open < hash) {
            const std::string selector = path.substr(0, hash) + "#*]";
            for (const auto& [field, list_row] : rm->second.rows) {
                if (list_row.conv != "list" || list_row.paths.empty() || list_row.paths[0] != selector) continue;
                const auto list = g.in->result.fields.find({fr.registry, fr.id, field});
                if (list == g.in->result.fields.end()) break;
                const auto edits = registry_rows(list->second);
                if (std::none_of(edits.begin(), edits.end(), [](const ChainRow* r) {
                        return r->element.on ? (r->element.leaf.empty() || r->element.leaf == "time") : r->list != registry::ListOp::None || r->op.set;
                    })) break;
                // the list binder's view of the list (bind_section_list): where it refuses every edit, no event is taken
                const registry::RegistrySpec* rs = g.in->schema->registry(fr.registry);
                const FieldSpec* list_spec = rs ? rs->field(field) : nullptr;
                std::vector<ListLeaf> leaves;
                if (!list_spec || !list_leaves({fr.registry, fr.id, field}, rm->second, true, &leaves).empty()) break;
                std::vector<std::string> paths;
                size_t at_time = leaves.size();
                for (size_t k = 0; k < leaves.size(); ++k) {
                    paths.push_back(leaves[k].path);
                    if (leaves[k].name == "time") at_time = k;
                }
                std::vector<std::vector<GdValueSlot>> events;
                std::string member;
                if (at_time == leaves.size() || !gd_variant_slots(section, b->entry, path.substr(0, open), path.substr(open + 1, hash - open - 1), paths, &events, &why) ||
                    !list_slots_refusal(events, leaves, true, &member).empty()) {
                    LOGD("registry (live): %s: its list %s takes no event of this moment: %s", fr.text().c_str(), field.c_str(), why.c_str());
                    break;
                }
                std::set<uintptr_t> moment;
                for (const GdValueSlot& s : slots) moment.insert(s.addr);
                std::vector<std::string> by;  // the writers whose list edits take an event of this moment
                auto name = [](std::vector<std::string>* names, const ChainRow& r) {
                    const std::string& who = r.mod.empty() ? r.who : r.mod;
                    if (!who.empty() && std::find(names->begin(), names->end(), who) == names->end()) names->push_back(who);
                };
                for (const uint8_t band : {uint8_t{0}, uint8_t{1}}) {
                    std::vector<ChainRow> mine;
                    for (const ChainRow* r : edits)
                        if ((r->generation ? 1 : 0) == band) mine.push_back(*r);
                    if (mine.empty() || !list_rows_refusal(mine, list_value(events, leaves, band, SIZE_MAX, SIZE_MAX, nullptr), *list_spec, fr.registry, field, events, leaves).empty())
                        continue;
                    for (size_t i = 0; i < events.size(); ++i) {
                        const uintptr_t at = events[i][at_time].addr;
                        bool claimed = false;
                        for (const ChainRow& r : mine)
                            if (list_leaf_edited(r, i, "time")) {
                                claimed = true;
                                if (moment.count(at)) name(&by, r);
                            }
                        if (claimed) std::erase_if(slots, [&](const GdValueSlot& s) { return s.addr == at; });
                    }
                }
                if (slots.empty()) {
                    // review-abil (coordinator decision): a moment whose every event a list edit sets waits, never refused nor
                    // switched off: no layer while fully claimed, a read is null with the reason, and the next binding after a
                    // claim ends (a list edit reverted or removed, its mod unloaded) writes the moment again in this world
                    auto join = [](const std::vector<std::string>& names) {
                        std::string s;
                        for (const std::string& n : names) s += (s.empty() ? "" : ", ") + n;
                        return s;
                    };
                    std::vector<std::string> of;
                    for (const ChainRow* r : registry_rows(fo)) name(&of, *r);
                    LiveField waiting{b->spec, {}, [](const std::vector<SlotBytes>&, std::vector<double>*) -> std::optional<Value> { return std::nullopt; }};
                    waiting.waiting = "every event of this moment is set by a list edit (" + join(by) + ")";
                    waiting.waiting_by = join(by), waiting.waiting_of = join(of);
                    LOGD("registry (live): %s waits: %s", fr.text().c_str(), waiting.waiting.c_str());
                    fields_target().insert_or_assign(b->ref, std::move(waiting));
                    return;
                }
                break;
            }
        }
        for (const GdValueSlot& s2 : slots)
            if ((!g.reading || g.initializing_entry) && !s2.f.writable)
                return refuse_mapping(fr, rows, "the game's value of this field is not writable on this game build", member0);
        return bind_event_time(b, slots);
    }
    refuse(fr, rows, "the live back-end does not write " + rw.conv + " fields yet");
}

// One generation's rows of a field (DESIGN 3.2): band 0 in the registry band, band 1 in the stack band.
// ---- items.toolWear (dev.32 round 3, G11b): Kiln's own value, held by kiln.items (lane G10's kiln.internal.toolwear) ----
// No game member holds what a tool's durability debit costs: kiln.items' per-use point (the weapon hit, the projectile spawn) applies
// the item's resolved registry value, above the older tool wear rules (Items.SetToolWearPerDebit, ToolBlock.WearPerDebit: gen-0
// owned layers there). The field's store slot is one Kiln-memory int32 cell per item, kept for the process: -1 while no registry
// layer is on it (a cell no store slot holds is set back to -1: a world's store reset forgets the slot). A layer evaluates over the
// game's own 1 in the registry band (generation 0: an older mod's relative op keeps the game's value as its base, decision 5) and,
// in the stack band (generation 1), over the value beneath: the band below, else the older rules' cost for the item (rules_cost),
// else the game's 1. After each flush tool_wear_written() gives every changed cell to set_registry_cost under the owner of the mod
// whose layer is on top (-1 when the layers went); kiln.items' full table (256 items in this process) refuses that entry. Items
// that are no tool with an item entity and durability of their own are refused per entry (kiln.toolwear status says so).
struct ToolWearCell {
    int32_t* cell = nullptr;
    int32_t sent = -1;       // what kiln.items has from the registry for the item
    KilnOwner sent_owner = 0;
    registry::FieldRef ref;  // the field the cell was last bound for (a refusal at the hand-over names it)
};
std::map<uint32_t, ToolWearCell> g_tool_wear;  // item id -> its cell (store_mutex)
bool g_tool_wear_due = false;                  // a hand-over waits for the tick thread (registry_live_publish)
int32_t* heap_tool_wear_cell() {
    static std::deque<int32_t> cells;  // a deque keeps every cell's address
    cells.push_back(-1);
    return &cells.back();
}
int32_t* (*g_tool_wear_cell)() = &heap_tool_wear_cell;  // host tests: cells in their made-up memory
const KilnToolWearInternalApi* tool_wear_service() {
    if (!g_api) return nullptr;
    const auto* t = static_cast<const KilnToolWearInternalApi*>(
        g_api->service(KilnStr{KILN_TOOLWEAR_INTERNAL_SERVICE, sizeof KILN_TOOLWEAR_INTERNAL_SERVICE - 1}, KILN_TOOLWEAR_INTERNAL_VERSION));
    return t && t->header.version == KILN_TOOLWEAR_INTERNAL_VERSION && t->header.size >= sizeof(KilnToolWearInternalApi) ? t : nullptr;
}
const KilnToolWearInternalApi* (*g_tool_wear_api)() = &tool_wear_service;
// Why kiln.items' per-use debit takes no value for the item (kiln.toolwear status, Kiln words); "" when it does, or when its
// catalog is not read yet (the value is taken, and applies once it is).
std::string tool_wear_status_refusal(uint32_t item) {
    const auto* t = g_api ? static_cast<const KilnToolWearApi*>(g_api->service(KilnStr{KILN_TOOLWEAR_SERVICE, sizeof KILN_TOOLWEAR_SERVICE - 1}, KILN_TOOLWEAR_VERSION))
                          : nullptr;
    if (!t || !t->status) return "tool wear per use is not available here (kiln.items' tool wear is not running)";
    KilnToolWearState st{};
    st.size = sizeof st;
    if (t->status(item, &st) != KILN_OK) return "tool wear per use is not available here (kiln.items did not answer)";
    if (st.ok || st.pending || std::strncmp(st.reason, "NoAuthoritativeWorld", 20) == 0) return "";
    if (std::strncmp(st.reason, "UnsupportedTool", 15) == 0)
        return "this item is no tool with an item entity and durability of its own: the game debits it no wear per use (a torch burns down "
               "another way)";
    if (std::strncmp(st.reason, "UnknownItem", 11) == 0) return "kiln.items does not know this item";
    return "tool wear per use is off on this game build (kiln.log says why)";
}
std::string (*g_tool_wear_refusal)(uint32_t item) = &tool_wear_status_refusal;

void bind_tool_wear(const std::shared_ptr<Binding>& b) {
    const uint32_t item = b->entry.id;
    if (!g.reading || g.initializing_entry) {
        if (!g_tool_wear_api()) return void(fail(b, "tool wear per use is not available here (kiln.items' per-use debit is not running)"));
        if (const std::string why = g_tool_wear_refusal(item); !why.empty()) return void(fail(b, why));
    }
    ToolWearCell& c = g_tool_wear[item];
    if (!c.cell) c.cell = g_tool_wear_cell();
    if (!c.cell) return void(fail(b, "Kiln has no memory left for the value"));
    const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
    if (!store_has(addr)) *c.cell = -1;
    c.ref = b->ref;
    LayerEval ev = [b, item](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        int32_t v = -1;
        std::memcpy(&v, below, 4);
        int64_t base = v;
        if (v < 0) {
            base = 1;  // the game's own one-point debit
            if (b->band)
                if (const auto* t = g_tool_wear_api()) {
                    KilnOwner o = 0;
                    if (const int32_t r = t->rules_cost(item, &o); r >= 0) base = r;  // the older rules' cost, the value beneath
                }
        }
        Value r;
        if (!evaluate_binding(b, Value::integer(base), &r, why)) return false;
        if (!r.numeric()) return fail(b, *why = "the result is not a number");
        if (!in_range(b->spec, r, why)) return fail(b, *why);
        const int32_t x = static_cast<int32_t>(r.kind == Value::Int ? r.i : std::llround(r.as_double()));
        std::memcpy(out, &x, 4);
        return true;
    };
    if (!put(b, -1, -1, addr, 4, std::move(ev))) return void(fail(b, "the field is not readable"));
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{addr, 4}}, [](const std::vector<SlotBytes>& bytes, std::vector<double>*) {
        int32_t v = -1;
        std::memcpy(&v, bytes[0].data(), 4);
        return std::optional<Value>(Value::integer(v < 0 ? 1 : v));
    }});
}

// The owner kiln.items counts a value's uses under: the live change of the mod whose layer is on top (its Gate write or
// kiln.registry.live change), else the registry's own (a data pack's edit).
KilnOwner tool_wear_owner(const std::string& mod) {
    KilnOwner best = 0;
    uint64_t order = 0;
    for (const auto& [h, c] : g.changes)
        if (!mod.empty() && c.mod == mod && c.order && !inactive_now(c) && !g.dead.count(c.owner) && c.order >= order) best = c.owner, order = c.order;
    return best ? best : registry_owner();
}

// After a flush: every cell whose value (or owner) changed goes to kiln.items. Tick thread only (set_registry_cost's rule):
// elsewhere it waits for registry_live_publish on the tick.
void tool_wear_written() {
    if (g_tool_wear.empty()) return;
    const auto* t = g_tool_wear_api();
    if (!t) return;
    if (g_api && g_api->on_tick_thread && !g_api->on_tick_thread()) return void(g_tool_wear_due = true);
    g_tool_wear_due = false;
    for (auto& [item, c] : g_tool_wear) {
        const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
        if (!store_has(addr)) *c.cell = -1;  // a slot the store forgot: no registry value
        int32_t v = -1;
        std::memcpy(&v, c.cell, 4);
        if (v < 0) v = -1;
        KilnOwner owner = 0;
        if (v >= 0) {
            Slot slot;
            std::string mod;
            if (store_slot_copy(addr, &slot))
                for (const Layer& l : slot.layers)
                    if (is_registry_layer_seq(l.seq)) mod = l.mod;  // the last is the one on top
            owner = tool_wear_owner(mod);
        }
        if (v == c.sent && owner == c.sent_owner) continue;
        const KilnResult rc = t->set_registry_cost(item, v, owner);
        if (rc == KILN_OK) {
            c.sent = v, c.sent_owner = owner;
            continue;
        }
        if (rc == KILN_ERR_WRONG_THREAD) {
            g_tool_wear_due = true;
            continue;
        }
        const std::string why = rc == KILN_ERR_BUFFER_TOO_SMALL
                                    ? "kiln.items keeps tool wear values for 256 items per game process and has no room left: this item keeps the wear it had"
                                    : rc == KILN_ERR_UNAVAILABLE ? "tool wear per use is off on this game build (kiln.log says why)"
                                                                 : "kiln.items did not take the value (" + std::to_string(rc) + ")";
        if (g.in)
            if (const auto fo = g.in->result.fields.find(c.ref); fo != g.in->result.fields.end()) refuse(c.ref, registry_rows(fo->second), why);
    }
}
// A world ends: kiln.items forgets the registry's values (the next world's bindings give them again).
void tool_wear_world_stop() {
    const auto* t = g_tool_wear_api();
    for (auto& [item, c] : g_tool_wear) {
        if (c.sent < 0) continue;
        if (t && (!g_api || !g_api->on_tick_thread || g_api->on_tick_thread())) {
            if (t->set_registry_cost(item, -1, 0) == KILN_OK) c.sent = -1, c.sent_owner = 0;
        } else {
            g_tool_wear_due = true;
        }
    }
}

// ---- items.attackSpeed (attr-gear): Kiln's own value, held by kiln.combat (kiln.internal.actionspeed v1, actionspeed_internal.h) ----
// No game member holds an item's attack speed (the Attack Speed tooltip row is display only): kiln.combat's action speed classifier
// multiplies every classified action that uses the item by the registry's factor for it (1: the game's; 1.25: 25 % faster), beside
// the mods' ActionSpeed.SetItem values. The field's store slot is one Kiln-memory double cell per item, kept for the process: -1
// while no registry layer is on it. A layer evaluates over the game's own 1 in either band. After each flush action_speed_written()
// gives every changed cell to set_registry_item_rate under the owner of the mod whose layer is on top (1 when the layers went).
// The item's Attack Speed row, where it has one, shows its own seconds divided by the factor (unless attackSpeedShown sets it).
struct ActionSpeedCell {
    double* cell = nullptr;
    double sent = -1;
    KilnOwner sent_owner = 0;
    registry::FieldRef ref;
};
std::map<uint32_t, ActionSpeedCell> g_action_speed;  // item id -> its cell (store_mutex)
bool g_action_speed_due = false;                     // a hand-over waits for the tick thread (registry_live_publish)
double* heap_action_speed_cell() {
    static std::deque<double> cells;  // a deque keeps every cell's address
    cells.push_back(-1);
    return &cells.back();
}
double* (*g_action_speed_cell)() = &heap_action_speed_cell;  // host tests: cells in their made-up memory
const KilnActionSpeedInternalApi* action_speed_service() {
    if (!g_api) return nullptr;
    const auto* t = static_cast<const KilnActionSpeedInternalApi*>(
        g_api->service(KilnStr{KILN_ACTIONSPEED_INTERNAL_SERVICE, sizeof KILN_ACTIONSPEED_INTERNAL_SERVICE - 1}, KILN_ACTIONSPEED_INTERNAL_VERSION));
    return t && t->header.version == KILN_ACTIONSPEED_INTERNAL_VERSION && t->header.size >= sizeof(KilnActionSpeedInternalApi) ? t : nullptr;
}
const KilnActionSpeedInternalApi* (*g_action_speed_api)() = &action_speed_service;

void bind_action_speed(const std::shared_ptr<Binding>& b) {
    const uint32_t item = b->entry.id;
    if ((!g.reading || g.initializing_entry) && !g_action_speed_api())
        return void(fail(b, "an item's attack speed is not available here (kiln.combat's action speed is not running)"));
    ActionSpeedCell& c = g_action_speed[item];
    if (!c.cell) c.cell = g_action_speed_cell();
    if (!c.cell) return void(fail(b, "Kiln has no memory left for the value"));
    const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
    if (!store_has(addr)) *c.cell = -1;
    c.ref = b->ref;
    LayerEval ev = [b](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        double v = -1;
        std::memcpy(&v, below, 8);
        Value r;
        if (!evaluate_binding(b, Value::number(v < 0 ? 1.0 : v), &r, why)) return false;
        if (!r.numeric()) return fail(b, *why = "the result is not a number");
        if (!in_range(b->spec, r, why)) return fail(b, *why);
        const double x = r.as_double();
        std::memcpy(out, &x, 8);
        return true;
    };
    if (!put(b, -1, -1, addr, 8, std::move(ev))) return void(fail(b, "the field is not readable"));
    std::vector<LiveSlot> slots = {{addr, 8}};
    // the item's own Attack Speed row (display only) shows its seconds divided by the factor, unless attackSpeedShown sets the row.
    // Only in a server world (a dedicated server, a host): a joined client's speed is the server's (kiln.combat leaves this table out
    // there), and so is its row, which the content sync brings (attr-gear review: a client's own factor kept the row off the game's
    // when its server had none)
    const bool shown = g.in->result.fields.count({b->ref.registry, b->ref.id, "attackSpeedShown"}) != 0 || g.world_kind != KILN_WORLD_SERVER;
    const auto rm = g.in->regmap->registries.find(b->ref.registry);
    const auto sr = rm == g.in->regmap->registries.end() ? decltype(rm->second.rows.end()){} : rm->second.rows.find("attackSpeedShown");
    GdValueSlot s;
    std::string why;
    if (!shown && !g.reading && !g.standin_mode && rm != g.in->regmap->registries.end() && sr != rm->second.rows.end() && sr->second.row_loca &&
        gd_item_row_slot(b->entry, sr->second.row_loca, &s, &why)) {
        if (g.planning) g.planning->dependent = true;
        LayerEval tip = [addr](const uint8_t* below, uint8_t, uint8_t* out, std::string*) {
            double rate = -1;
            store_effective(addr, 8, reinterpret_cast<uint8_t*>(&rate));
            int32_t ms = 0;
            std::memcpy(&ms, below, 4);
            if (!(rate > 0) || rate == 1) return std::memcpy(out, below, 4), true;  // the game's own speed: the row as it is
            const int32_t n = static_cast<int32_t>(std::clamp<int64_t>(std::llround(ms / rate), INT32_MIN, INT32_MAX));
            std::memcpy(out, &n, 4);
            return true;
        };
        if (put_at(b, s.kind, s.id, -1, -1, s.addr, 4, std::move(tip))) slots.push_back({s.addr, 4});
    }
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, std::move(slots), [](const std::vector<SlotBytes>& bytes, std::vector<double>*) {
        double v = -1;
        std::memcpy(&v, bytes[0].data(), 8);
        return std::optional<Value>(Value::number(v < 0 ? 1.0 : v));
    }});
}
// After a flush: every cell whose value (or owner) changed goes to kiln.combat. Tick thread only (set_registry_item_rate's rule):
// elsewhere it waits for registry_live_publish on the tick.
void action_speed_written() {
    if (g_action_speed.empty()) return;
    const auto* t = g_action_speed_api();
    if (!t) return;
    if (g_api && g_api->on_tick_thread && !g_api->on_tick_thread()) return void(g_action_speed_due = true);
    g_action_speed_due = false;
    for (auto& [item, c] : g_action_speed) {
        const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
        if (!store_has(addr)) *c.cell = -1;  // a slot the store forgot: no registry value
        double v = *c.cell;
        if (!(v >= 0)) v = -1;
        KilnOwner owner = 0;
        if (v >= 0) {
            Slot slot;
            std::string mod;
            if (store_slot_copy(addr, &slot))
                for (const Layer& l : slot.layers)
                    if (is_registry_layer_seq(l.seq)) mod = l.mod;  // the last is the one on top
            owner = tool_wear_owner(mod);
        }
        if (v == c.sent && owner == c.sent_owner) continue;
        const KilnResult rc = t->set_registry_item_rate(item, v < 0 ? 1.0 : v, owner);
        if (rc == KILN_OK) {
            c.sent = v, c.sent_owner = owner;
            continue;
        }
        if (rc == KILN_ERR_WRONG_THREAD) {
            g_action_speed_due = true;
            continue;
        }
        const std::string why = rc == KILN_ERR_BUFFER_TOO_SMALL ? "kiln.combat's table of item attack speeds is full: this item keeps the speed it had"
                                                                : "kiln.combat did not take the value (" + std::to_string(rc) + ")";
        if (g.in)
            if (const auto fo = g.in->result.fields.find(c.ref); fo != g.in->result.fields.end()) refuse(c.ref, registry_rows(fo->second), why);
    }
}
// A world ends: kiln.combat forgets the registry's values (the next world's bindings give them again).
void action_speed_world_stop() {
    const auto* t = g_action_speed_api();
    for (auto& [item, c] : g_action_speed) {
        if (c.sent < 0) continue;
        if (t && (!g_api || !g_api->on_tick_thread || g_api->on_tick_thread())) {
            if (t->set_registry_item_rate(item, 1.0, 0) == KILN_OK) c.sent = -1, c.sent_owner = 0;
        } else {
            g_action_speed_due = true;
        }
    }
}

// ---- creatures.visibilityRange (dev.33.37): Kiln's own value, held by kiln.world (kiln.world.relevance v1) ----
// No game member holds an arbitrary per-template visibility range: kiln.world.relevance hooks RelevanceScalar,
// RelevanceAvx2 and ObserverList lazily when a non-zero range is set. Each template gets one Kiln-memory double cell
// (-1 when no registry layer is on it; >= 0 when set by registry, where 0 restores the game's own rule).
struct VisibilityRangeCell {
    double* cell = nullptr;
    double sent = -1;
    KilnOwner sent_owner = 0;
    registry::FieldRef ref;
};
std::map<std::array<uint8_t, 16>, VisibilityRangeCell> g_vis_range;  // template GUID -> its cell (store_mutex)
bool g_vis_range_due = false;  // a hand-over waits for the tick thread (registry_live_publish)
double* heap_vis_range_cell() {
    static std::deque<double> cells;
    cells.push_back(-1);
    return &cells.back();
}
double* (*g_vis_range_cell)() = &heap_vis_range_cell;  // host tests: cells in their arena
const KilnWorldRelevanceApi* vis_range_service() {
    if (!g_api) return nullptr;
    const auto* t = static_cast<const KilnWorldRelevanceApi*>(
        g_api->service(KilnStr{KILN_WORLD_RELEVANCE_SERVICE, sizeof KILN_WORLD_RELEVANCE_SERVICE - 1}, KILN_WORLD_RELEVANCE_VERSION));
    return t && t->header.version == KILN_WORLD_RELEVANCE_VERSION && t->header.size >= sizeof(KilnWorldRelevanceApi) &&
                   t->available && t->set_registry && t->get_template
               ? t
               : nullptr;
}
const KilnWorldRelevanceApi* (*g_vis_range_api)() = &vis_range_service;

void bind_visibility_range(const std::shared_ptr<Binding>& b, const std::string& guid_str) {
    std::array<uint8_t, 16> guid{};
    if (guid_str.size() != 36 || !guid_parse(guid_str, guid.data()))
        std::memcpy(guid.data(), b->entry.guid, 16);
    if ((!g.reading || g.initializing_entry) &&
        (g.world_kind == KILN_WORLD_SERVER || g.world_kind >= KILN_WORLD_KINDS)) {
        const auto* t = g_vis_range_api();
        if (!t || !t->available())
            return void(fail(b, "creature visibility range is not available here (world.relevance_range is off on this build)"));
    }
    VisibilityRangeCell& c = g_vis_range[guid];
    if (!c.cell) c.cell = g_vis_range_cell();
    if (!c.cell) return void(fail(b, "Kiln has no memory left for the value"));
    const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
    if (!store_has(addr)) *c.cell = -1;
    c.ref = b->ref;
    LayerEval ev = [b, guid](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        double v = -1;
        std::memcpy(&v, below, 8);
        double base = v < 0 ? 0.0 : v;
        if (v < 0) {
            if (const auto* t = g_vis_range_api()) {
                KilnWorldRelevanceTemplateInfo info{sizeof(KilnWorldRelevanceTemplateInfo)};
                if (t->get_template(guid.data(), &info) == KILN_OK && info.owner_meters > 0.0f)
                    base = static_cast<double>(info.owner_meters);
            }
        }
        Value r;
        if (!evaluate_binding(b, Value::number(base), &r, why)) return false;
        if (!r.numeric()) return fail(b, *why = "the result is not a number");
        if (!in_range(b->spec, r, why)) return fail(b, *why);
        const double x = r.as_double();
        std::memcpy(out, &x, 8);
        return true;
    };
    if (!put(b, -1, -1, addr, 8, std::move(ev))) return void(fail(b, "the field is not readable"));
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{addr, 8}}, [guid](const std::vector<SlotBytes>& bytes, std::vector<double>*) {
        double v = -1;
        std::memcpy(&v, bytes[0].data(), 8);
        if (v >= 0.0) return std::optional<Value>(Value::number(v));
        if (const auto* t = g_vis_range_api()) {
            KilnWorldRelevanceTemplateInfo info{sizeof(KilnWorldRelevanceTemplateInfo)};
            if (t->get_template(guid.data(), &info) == KILN_OK && info.range_meters > 0.0f)
                return std::optional<Value>(Value::number(static_cast<double>(info.range_meters)));
        }
        return std::optional<Value>(Value::number(0.0));
    }});
}

void visibility_range_written() {
    if (g_vis_range.empty()) return;
    if (g.world_kind != KILN_WORLD_SERVER && g.world_kind < KILN_WORLD_KINDS) return;
    const auto* t = g_vis_range_api();
    if (!t) return;
    if (g_api && g_api->on_tick_thread && !g_api->on_tick_thread()) return void(g_vis_range_due = true);
    g_vis_range_due = false;
    for (auto& [guid, c] : g_vis_range) {
        const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
        if (!store_has(addr)) *c.cell = -1;
        double v = *c.cell;
        if (!(v >= 0.0)) v = -1;
        KilnOwner owner = 0;
        if (v >= 0.0) {
            Slot slot;
            std::string mod;
            if (store_slot_copy(addr, &slot))
                for (const Layer& l : slot.layers)
                    if (is_registry_layer_seq(l.seq)) mod = l.mod;
            owner = tool_wear_owner(mod);
        }
        if (v == c.sent && owner == c.sent_owner) continue;
        const KilnResult rc = t->set_registry(guid.data(), v < 0.0 ? -1.0f : static_cast<float>(v), owner);
        if (rc == KILN_OK) {
            c.sent = v, c.sent_owner = owner;
            continue;
        }
        if (rc == KILN_ERR_WRONG_THREAD) {
            g_vis_range_due = true;
            continue;
        }
        const std::string why = rc == KILN_ERR_UNAVAILABLE
                                    ? "creature visibility range is off on this build (world.relevance_range)"
                                    : "kiln.world.relevance did not take the value (" + std::to_string(rc) + ")";
        if (g.in)
            if (const auto fo = g.in->result.fields.find(c.ref); fo != g.in->result.fields.end())
                refuse(c.ref, registry_rows(fo->second), why);
    }
}

void visibility_range_world_stop() {
    const auto* t = g_vis_range_api();
    for (auto& [guid, c] : g_vis_range) {
        if (c.sent < 0.0) continue;
        if (t && (!g_api || !g_api->on_tick_thread || g_api->on_tick_thread())) {
            if (t->set_registry(guid.data(), -1.0f, 0) == KILN_OK) c.sent = -1, c.sent_owner = 0;
        } else {
            g_vis_range_due = true;
        }
    }
}

// ---- fishing.catchCountFactor (1.0): Kiln's own value, held by kiln.fishing ----
// The game hands out one item per catch, a fixed number in its code; kiln.fishing multiplies it at the handout, hooked lazily
// on the first factor that is not 1. Each catch template gets one Kiln-memory double cell (-1 when no registry layer is on it).
struct CatchCountCell {
    double* cell = nullptr;
    double sent = -1;
    KilnOwner sent_owner = 0;
    registry::FieldRef ref;
};
std::map<std::array<uint8_t, 16>, CatchCountCell> g_catch_count;  // template GUID -> its cell (store_mutex)
bool g_catch_count_due = false;  // a hand-over waits for the tick thread (registry_live_publish)
double* heap_catch_count_cell() {
    static std::deque<double> cells;
    cells.push_back(-1);
    return &cells.back();
}
double* (*g_catch_count_cell)() = &heap_catch_count_cell;  // host tests: cells in their arena
const KilnFishingApi* catch_count_service() {
    if (!g_api) return nullptr;
    const auto* t = static_cast<const KilnFishingApi*>(
        g_api->service(KilnStr{KILN_FISHING_SERVICE, sizeof KILN_FISHING_SERVICE - 1}, KILN_FISHING_VERSION));
    return t && t->header.version == KILN_FISHING_VERSION && t->header.size >= sizeof(KilnFishingApi) && t->available &&
                   t->set_registry_factor && t->get_registry_factor
               ? t
               : nullptr;
}
const KilnFishingApi* (*g_catch_count_api)() = &catch_count_service;

void bind_catch_count(const std::shared_ptr<Binding>& b, const std::string& guid_str) {
    std::array<uint8_t, 16> guid{};
    if (guid_str.size() != 36 || !guid_parse(guid_str, guid.data()))
        std::memcpy(guid.data(), b->entry.guid, 16);
    if ((!g.reading || g.initializing_entry) &&
        (g.world_kind == KILN_WORLD_SERVER || g.world_kind >= KILN_WORLD_KINDS)) {
        const auto* t = g_catch_count_api();
        if (!t || !t->available())
            return void(fail(b, "the catch count is not available here (fishing.catch_count is off on this build)"));
    }
    CatchCountCell& c = g_catch_count[guid];
    if (!c.cell) c.cell = g_catch_count_cell();
    if (!c.cell) return void(fail(b, "Kiln has no memory left for the value"));
    const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
    if (!store_has(addr)) *c.cell = -1;
    c.ref = b->ref;
    LayerEval ev = [b](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        double v = -1;
        std::memcpy(&v, below, 8);
        Value r;
        if (!evaluate_binding(b, Value::number(v < 0 ? 1.0 : v), &r, why)) return false;  // the game's own count: one
        if (!r.numeric()) return fail(b, *why = "the result is not a number");
        if (!in_range(b->spec, r, why)) return fail(b, *why);
        const double x = r.as_double();
        std::memcpy(out, &x, 8);
        return true;
    };
    if (!put(b, -1, -1, addr, 8, std::move(ev))) return void(fail(b, "the field is not readable"));
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{addr, 8}}, [](const std::vector<SlotBytes>& bytes, std::vector<double>*) {
        double v = -1;
        std::memcpy(&v, bytes[0].data(), 8);
        return std::optional<Value>(Value::number(v >= 0.0 ? v : 1.0));
    }});
}

void catch_count_written() {
    if (g_catch_count.empty()) return;
    if (g.world_kind != KILN_WORLD_SERVER && g.world_kind < KILN_WORLD_KINDS) return;
    const auto* t = g_catch_count_api();
    if (!t) return;
    if (g_api && g_api->on_tick_thread && !g_api->on_tick_thread()) return void(g_catch_count_due = true);
    g_catch_count_due = false;
    for (auto& [guid, c] : g_catch_count) {
        const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
        if (!store_has(addr)) *c.cell = -1;
        double v = *c.cell;
        if (!(v >= 0.0)) v = -1;
        KilnOwner owner = 0;
        if (v >= 0.0) {
            Slot slot;
            std::string mod;
            if (store_slot_copy(addr, &slot))
                for (const Layer& l : slot.layers)
                    if (is_registry_layer_seq(l.seq)) mod = l.mod;
            owner = tool_wear_owner(mod);
        }
        if (v == c.sent && owner == c.sent_owner) continue;
        const KilnResult rc = t->set_registry_factor(guid.data(), v < 0.0 ? -1.0f : static_cast<float>(v), owner);
        if (rc == KILN_OK) {
            c.sent = v, c.sent_owner = owner;
            continue;
        }
        if (rc == KILN_ERR_WRONG_THREAD) {
            g_catch_count_due = true;
            continue;
        }
        const std::string why = rc == KILN_ERR_UNAVAILABLE ? "the catch count is off on this build (fishing.catch_count)"
                                                           : "kiln.fishing did not take the value (" + std::to_string(rc) + ")";
        if (g.in)
            if (const auto fo = g.in->result.fields.find(c.ref); fo != g.in->result.fields.end())
                refuse(c.ref, registry_rows(fo->second), why);
    }
}

void catch_count_world_stop() {
    const auto* t = g_catch_count_api();
    for (auto& [guid, c] : g_catch_count) {
        if (c.sent < 0.0) continue;
        if (t && (!g_api || !g_api->on_tick_thread || g_api->on_tick_thread())) {
            if (t->set_registry_factor(guid.data(), -1.0f, 0) == KILN_OK) c.sent = -1, c.sent_owner = 0;
        } else {
            g_catch_count_due = true;
        }
    }
}

// ---- items.configs keyed by a mod attribute's id (lane modattr-equip): Kiln's own value, held by kiln.combat (kiln.internal.modbonus) ----
// A mod attribute's bonus on an item is data, as the game's config bonuses are: the item's `configs` key of the attribute's id (any of its four
// ids). No game config holds it (the game's programs never read it): its store slot is one Kiln-memory double cell per (item, attribute), kept
// for the process, NaN while no registry layer is on it. Composition gives such a key a 0 below the registry (compose.cpp map_target with
// registry::g_map_key_facts), so relative edits stack; a layer evaluates over 0 in either band. After each flush mod_bonus_written() hands
// every changed cell to kiln.combat's item table (0 when the layers went), which sums it with the gear blocks' bonuses and applies it to
// whoever has the item active, from the next step. Its value is the same on every side, but only a server world applies it: a joined client's tooltip shows its server's
// (kiln.combat's relay), never its own registry's.
struct ModBonusCell {
    double* cell = nullptr;
    double sent = 0;
    registry::FieldRef ref;
};
std::map<std::pair<uint32_t, uint32_t>, ModBonusCell> g_mod_bonus;  // (item id, attribute id) -> its cell (store_mutex)
bool g_mod_bonus_due = false;                                        // a hand-over waits for the tick thread (registry_live_publish)
double* heap_mod_bonus_cell() {
    static std::deque<double> cells;  // a deque keeps every cell's address
    cells.push_back(std::nan(""));
    return &cells.back();
}
double* (*g_mod_bonus_cell)() = &heap_mod_bonus_cell;  // host tests: cells in their made-up memory
const KilnModBonusInternalApi* mod_bonus_service() {
    if (!g_api) return nullptr;
    const auto* t = static_cast<const KilnModBonusInternalApi*>(
        g_api->service(KilnStr{KILN_MODBONUS_INTERNAL_SERVICE, sizeof KILN_MODBONUS_INTERNAL_SERVICE - 1}, KILN_MODBONUS_INTERNAL_VERSION));
    return t && t->header.version == KILN_MODBONUS_INTERNAL_VERSION && t->header.size >= sizeof(KilnModBonusInternalApi) ? t : nullptr;
}
const KilnModBonusInternalApi* (*g_mod_bonus_api)() = &mod_bonus_service;

// The id of an items.configs key ("0x" and 8 hex digits), 0 for any other registry, map or key.
uint32_t items_config_id(const std::string& registry, const std::string& map, const std::string& key) {
    if (registry != "items" || map != "configs" || key.size() != 10 || key[0] != '0' || (key[1] != 'x' && key[1] != 'X')) return 0;
    char* end = nullptr;
    const unsigned long id = std::strtoul(key.c_str() + 2, &end, 16);
    return end && !*end && id && id <= 0xffffffffUL ? static_cast<uint32_t>(id) : 0;
}

// The attribute id of an items.configs key that is a mod attribute's bonus: a defined mod attribute's id (kiln.combat), or one a
// data pack named by the attribute's key ("configs.mymod:echo": a mod attribute whether or not its mod has defined it yet: a
// dedicated server composes and binds GameStart before OnLoad). 0: a game config's key. A key that is both (a clash) never gets
// here: composition refused it.
uint32_t mod_bonus_key(const std::string& registry, const std::string& map, const std::string& key) {
    const uint32_t id = items_config_id(registry, map, key);
    if (!id) return 0;
    if (registry::named_mod_attribute(id, nullptr)) return id;
    const auto* t = g_mod_bonus_api();
    return t && t->is_mod_attribute(id) ? id : 0;
}

// registry::g_map_key_facts: whether an items.configs key is a defined mod attribute's id (kiln.combat) and whether a game program
// declares it (kiln.gamedata's config vocabulary: 2 while the programs are unread).
bool map_key_facts(const std::string& registry, const std::string& map, const std::string& key, registry::MapKeyFacts* out) {
    const uint32_t id = items_config_id(registry, map, key);
    if (!id) return false;
    const auto* t = g_mod_bonus_api();
    out->mod = t && t->is_mod_attribute(id);
    const GdConfigDeclaredFn declared = gd_config_declared_hook();
    out->game = declared ? declared(id, true) : 2;
    return true;
}
const bool g_map_key_facts_set = (registry::g_map_key_facts = &map_key_facts, true);

void bind_mod_bonus(const std::shared_ptr<Binding>& b, uint32_t attribute) {
    const uint32_t item = b->entry.id;
    if ((!g.reading || g.initializing_entry) && !g_mod_bonus_api())
        return void(fail(b, "a mod attribute's bonus on an item is not available here (kiln.combat's item bonuses are not running)"));
    ModBonusCell& c = g_mod_bonus[{item, attribute}];
    if (!c.cell) c.cell = g_mod_bonus_cell();
    if (!c.cell) return void(fail(b, "Kiln has no memory left for the value"));
    const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
    if (!store_has(addr)) *c.cell = std::nan("");
    c.ref = b->ref;
    LayerEval ev = [b](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        double v = 0;
        std::memcpy(&v, below, 8);
        Value r;
        if (!evaluate_binding(b, Value::number(std::isnan(v) ? 0.0 : v), &r, why)) return false;
        if (!r.numeric()) return fail(b, *why = "the result is not a number");
        if (!std::isfinite(r.as_double())) return fail(b, *why = "the result is no finite number");
        if (!in_range(b->spec, r, why)) return fail(b, *why);
        const double x = r.as_double();
        std::memcpy(out, &x, 8);
        return true;
    };
    if (!put(b, -1, -1, addr, 8, std::move(ev))) return void(fail(b, "the field is not readable"));
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{addr, 8}}, [](const std::vector<SlotBytes>& bytes, std::vector<double>*) {
        double v = 0;
        std::memcpy(&v, bytes[0].data(), 8);
        return std::optional<Value>(Value::number(std::isnan(v) ? 0.0 : v));
    }});
}
// After a flush: every cell whose value changed goes to kiln.combat. Tick thread only (set_registry_item_bonus's rule): elsewhere it
// waits for registry_live_publish on the tick.
void mod_bonus_written() {
    if (g_mod_bonus.empty()) return;
    const auto* t = g_mod_bonus_api();
    if (!t) return;
    if (g_api && g_api->on_tick_thread && !g_api->on_tick_thread()) return void(g_mod_bonus_due = true);
    g_mod_bonus_due = false;
    for (auto& [k, c] : g_mod_bonus) {
        const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
        if (!store_has(addr)) *c.cell = std::nan("");  // a slot the store forgot: no registry value
        const double v = std::isnan(*c.cell) ? 0.0 : *c.cell;
        if (v == c.sent) continue;
        const KilnResult rc = t->set_registry_item_bonus(k.first, k.second, v);
        if (rc == KILN_OK) {
            c.sent = v;
            continue;
        }
        if (rc == KILN_ERR_WRONG_THREAD) {
            g_mod_bonus_due = true;
            continue;
        }
        const std::string why = rc == KILN_ERR_BUFFER_TOO_SMALL ? "kiln.combat's table of item bonuses is full: this item keeps the bonus it had"
                                                                : "kiln.combat did not take the value (" + std::to_string(rc) + ")";
        if (g.in)
            if (const auto fo = g.in->result.fields.find(c.ref); fo != g.in->result.fields.end()) refuse(c.ref, registry_rows(fo->second), why);
    }
}
// A world ends: kiln.combat forgets the registry's bonuses (the next world's bindings give them again).
void mod_bonus_world_stop() {
    const auto* t = g_mod_bonus_api();
    if (!t) return;
    if (g_api && g_api->on_tick_thread && !g_api->on_tick_thread()) return void(g_mod_bonus_due = true);
    if (t->clear_registry() == KILN_OK)
        for (auto& [k, c] : g_mod_bonus) c.sent = 0;
}

// ---- storage.craftingStock after the start (0.2.0-dev.32.3, cstock-live step 2): kiln-items' live crafting-stock overlay ----
// Whether a placed container is crafting stock is fixed when the world creates it, from the template it loaded at its first
// step (out/research/rcstock/ANSWER.md): the boot back-end writes the start's values into the templates (as before; the join
// compares them), and a value composed after the start reaches the game through kiln-items' overlay of the bases' crafting stock
// lists (kiln.internal.basestock v1, basestock_internal.h). The field's store slot is one Kiln-memory int32 cell per template
// (-1: no registry layer; 0 / 1), its layers evaluated over the value below the registry (the game's, with the older writers);
// after each flush base_stock_written() hands every changed cell to the overlay by the template's GUID (-1 when the layers
// went), and a world's end clears it. The overlay compares each value with the world's own component, so a start's value never
// makes an entry twice. An entry that needs the overlay (its value differs from what the world's template holds) is refused
// alone while the overlay cannot do it: off on this build or stood down (status), or, for a container made crafting stock,
// while the area deposit's guard cannot go in (removals only); a template without an inventory never becomes crafting stock.
struct BaseStockCell {
    int32_t* cell = nullptr;
    int32_t sent = -1;       // what kiln-items holds from the registry for the template
    uint8_t guid[16] = {};
    registry::FieldRef ref;  // the field the cell was last bound for (a refusal at the hand-over names it)
    bool world_has = false;  // this world's template holds the component: that value needs no overlay
};
std::map<std::string, BaseStockCell> g_base_stock;  // template GUID text -> its cell (store_mutex)
int32_t* (*g_base_stock_cell)() = &heap_tool_wear_cell;  // host tests: cells in their made-up memory
const KilnBaseStockInternalApi* base_stock_service() { return kitems::basestock::table(g_api); }
const KilnBaseStockInternalApi* (*g_base_stock_api)() = &base_stock_service;
bool guid_bytes(const std::string& text, uint8_t out[16]) {
    std::string hex;
    for (char c : text)
        if (std::isxdigit(static_cast<unsigned char>(c))) hex += c;
        else if (c != '-') return false;
    if (hex.size() != 32) return false;
    for (int i = 0; i < 16; ++i) out[i] = static_cast<uint8_t>(std::stoi(hex.substr(2 * i, 2), nullptr, 16));
    return true;
}
// The value below the registry band: the game's own, with the older writers' rows (the base where no chain holds the field)
bool base_stock_game(const registry::FieldRef& fr) {
    if (const auto it = g.in->result.fields.find(fr); it != g.in->result.fields.end()) {
        const Value v = registry::saves::before_registry(it->second);
        if (v.kind == Value::Bool) return v.b;
    }
    if (const auto reg_it = g.in->base.registries.find(fr.registry); reg_it != g.in->base.registries.end())
        for (const auto& e : reg_it->second)
            if (e.id == fr.id) {
                const auto f = e.fields.find(fr.field);
                return f != e.fields.end() && f->second.kind == Value::Bool && f->second.b;
            }
    if (const auto def = g.in->result.definitions.find({fr.registry, fr.id}); def != g.in->result.definitions.end()) {
        const auto f = def->second.constructor_values.find(fr.field);
        return f != def->second.constructor_values.end() && f->second.kind == Value::Bool && f->second.b;
    }
    return false;
}
bool base_stock_container(const registry::FieldRef& fr) {
    if (const auto reg_it = g.in->base.registries.find(fr.registry); reg_it != g.in->base.registries.end())
        for (const auto& e : reg_it->second)
            if (e.id == fr.id) return e.traits.count("container") != 0;
    if (const auto def = g.in->result.definitions.find({fr.registry, fr.id}); def != g.in->result.definitions.end())
        return def->second.traits.count("container") != 0;
    return false;
}
// Whether this world's template holds the crafting stock component: its area deposit switch (the component's one member, the
// areaDeposit row's path) is there. False where the regmap has no such row.
bool base_stock_world_has(uint32_t section, const Entry& entry) {
    const auto rm = g.in->regmap->registries.find("storage");
    if (rm == g.in->regmap->registries.end()) return false;
    const auto row = rm->second.rows.find("areaDeposit");
    if (row == rm->second.rows.end() || row->second.paths.empty()) return false;
    GdValueSlot s;
    std::string why;
    return gd_value_slot(section, entry, row->second.paths[0], &s, &why);
}
std::string base_stock_why(const KilnBaseStockInternalApi* t, uint32_t* status) {
    char why[256] = "kiln-items' crafting stock overlay is not running";
    *status = t ? t->status(why, sizeof why) : KILN_BASESTOCK_UNAVAILABLE;
    return why;
}
void bind_base_stock(const std::shared_ptr<Binding>& b, const std::vector<const ChainRow*>& rows, uint32_t section) {
    const registry::FieldRef& fr = b->ref;
    uint8_t guid[16] = {};
    const auto id = g.in->ids.find(fr.registry + "|" + fr.id);
    if (id == g.in->ids.end() || !guid_bytes(id->second, guid)) return refuse(fr, rows, "the entry is not in this world");
    const std::string key = guid_text(guid);
    BaseStockCell& c = g_base_stock[key];
    if (!c.cell) c.cell = g_base_stock_cell();
    if (!c.cell) return refuse(fr, rows, "Kiln has no memory left for the value");
    std::memcpy(c.guid, guid, 16);
    const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
    if (!store_has(addr)) *c.cell = -1;
    c.ref = fr;
    const bool game = base_stock_game(fr), world_has = base_stock_world_has(section, b->entry), container = base_stock_container(fr);
    c.world_has = world_has;
    LayerEval ev = [b, game, world_has, container](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
        int32_t v = -1;
        std::memcpy(&v, below, 4);
        Value r;
        if (!evaluate_binding(b, Value::boolean(v < 0 ? game : v != 0), &r, why)) return false;
        if (r.kind != Value::Bool) return fail(b, *why = "the result is not true or false");
        // only a value the world's template does not hold needs the overlay: it alone can be refused
        if (r.b != world_has && (!g.reading || g.initializing_entry)) {
            if (r.b && !container) return fail(b, *why = "only a container (an entry with an inventory) can be crafting stock");
            uint32_t status = KILN_BASESTOCK_UNAVAILABLE;
            const std::string state = base_stock_why(g_base_stock_api(), &status);
            if (!kitems::basestock::removals_apply(status))
                return fail(b, *why = "crafting stock cannot change after the start here (" + state +
                                      "); a change in a data pack applies at the next start");
            if (r.b && !kitems::basestock::adds_apply(status))
                return fail(b, *why = "a container made crafting stock after the start cannot be listed here (" + state +
                                      "); taking one out still works, and a change in a data pack applies at the next start");
        }
        const int32_t x = r.b ? 1 : 0;
        std::memcpy(out, &x, 4);
        return true;
    };
    if (!put_at(b, 16 + section, b->entry.id, -1, -1, addr, 4, std::move(ev))) return refuse(fr, rows, "the field is not readable");
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, {{addr, 4}}, [world_has](const std::vector<SlotBytes>& bytes, std::vector<double>*) {
        int32_t v = -1;
        std::memcpy(&v, bytes[0].data(), 4);
        return std::optional<Value>(Value::boolean(v < 0 ? world_has : v != 0));
    }});
}
// storage.areaDeposit of a container only the overlay made crafting stock: its template holds no switch (the component comes
// only with a start's edit), so it reads false and an edit of it is refused alone. False: not such an entry (bind as before).
bool base_stock_overlay_only(const std::shared_ptr<Binding>& b, const std::vector<const ChainRow*>& rows, uint32_t section,
                             const std::string& path) {
    const registry::FieldRef& fr = b->ref;
    if (fr.registry != "storage" || fr.field != "areaDeposit") return false;
    GdValueSlot s;
    std::string why;
    if (gd_value_slot(section, b->entry, path, &s, &why) || !s.absent) return false;
    const auto cs = g.in->result.fields.find({fr.registry, fr.id, "craftingStock"});
    if (cs == g.in->result.fields.end() || cs->second.result.kind != Value::Bool || !cs->second.result.b) return false;
    if (g.reading && !g.initializing_entry) {
        fields_target().insert_or_assign(b->ref, LiveField{b->spec, {}, [](const std::vector<SlotBytes>&, std::vector<double>*) {
            return std::optional<Value>(Value::boolean(false));
        }});
        return true;
    }
    refuse(fr, rows, "a container made crafting stock after the start takes no area deposits: its switch comes only with a change "
                     "made at the start (put the crafting stock in a data pack and restart)");
    return true;
}
// After a flush: every cell whose value changed goes to the overlay (any thread: kiln.internal.basestock's set is).
void base_stock_written() {
    if (g_base_stock.empty()) return;
    const auto* t = g_base_stock_api();
    if (!t) return;
    for (auto& [key, c] : g_base_stock) {
        if (!c.cell) continue;  // binding already refused this entry when the cell could not be allocated
        const uintptr_t addr = reinterpret_cast<uintptr_t>(c.cell);
        if (!store_has(addr)) *c.cell = -1;  // a slot the store forgot: no registry value
        int32_t v = -1;
        std::memcpy(&v, c.cell, 4);
        if (v < 0) v = -1;
        if (v == c.sent) continue;
        const KilnResult rc = t->set(c.guid, v);
        // a value the world's template already holds needs no overlay: an overlay that cannot take it changes nothing
        if (rc == KILN_OK || v < 0 || (v != 0) == c.world_has) {
            c.sent = v;
            continue;
        }
        uint32_t status = 0;
        const std::string state = base_stock_why(t, &status);
        const std::string why = rc == KILN_ERR_BUFFER_TOO_SMALL
                                    ? "kiln-items keeps crafting stock values for 1024 templates per game process and has no room left"
                                    : "crafting stock cannot change after the start here (" + state + ")";
        if (g.in)
            if (const auto fo = g.in->result.fields.find(c.ref); fo != g.in->result.fields.end()) refuse(c.ref, registry_rows(fo->second), why);
    }
}
// A world ends: the overlay forgets the registry's values (the next world's bindings give them again).
void base_stock_world_stop() {
    for (auto& [key, c] : g_base_stock) c.sent = -1;
    if (const auto* t = g_base_stock_api()) t->clear();
}

// attr-gear: a regmap row's tooltip row (RowSpec), or none
std::optional<RowSpec> spec_of_row(const rmap::Row& r, bool add) {
    if (!r.row_loca) return std::nullopt;
    RowSpec s;
    s.loca = r.row_loca, s.format = r.row_format, s.is_signed = r.row_signed, s.base = r.row_base, s.add = add;
    return s;
}
// The row an item field's binding writes: the row of the name its last edit used (a field one value with this one, regmap sameAs),
// else the field's own, else the row of a field one value with it, followed where the item has it and never added (launch.speed
// follows arrowSpeed's Arrow Speed row on a bow, and adds none to a staff)
std::optional<RowSpec> field_row(const std::shared_ptr<Binding>& b, const rmap::RegistryMap& rm, const rmap::Row& rw) {
    const std::string used = b->rows.empty() ? std::string() : b->rows.back().raw_map;
    if (!used.empty() && !registry::is_map_key(used))
        if (const auto it = rm.rows.find(used); it != rm.rows.end() && it->second.row_loca) return spec_of_row(it->second, true);
    if (rw.row_loca) return spec_of_row(rw, true);
    for (const auto& [f, r] : rm.rows)
        if (r.same_as == b->ref.field && r.row_loca) return spec_of_row(r, false);
    return std::nullopt;
}
// A raw map key's row (attr-gear R2, items.configs): the equipment config's row in gear_rows.g.h, or none
std::optional<RowSpec> gear_row_spec(const std::string& key) {
    if (key.size() != 10 || key.rfind("0x", 0) != 0) return std::nullopt;
    const auto* gr = registry::gear_rows::gear_row(static_cast<uint32_t>(std::stoul(key.substr(2), nullptr, 16)));
    if (!gr || !gr->row) return std::nullopt;
    RowSpec s;
    s.loca = gr->row, s.format = gr->format, s.is_signed = gr->is_signed, s.scale = gr->scale;
    return s;
}
// attr-gear: a plain member's tooltip row (items.launch.speed and arrowSpeed: a bow's Arrow Speed row, the share above 75 m/s): the
// row follows the member where the item has it; where it has none, one is added only when the field's edit names the row's field
void follow_row(const std::shared_ptr<Binding>& b, uintptr_t addr, const Field& f, const RowSpec& spec) {
    if (g.reading || g.standin_mode) return;
    GdValueSlot s;
    std::string why;
    if (gd_item_row_slot(b->entry, spec.loca, &s, &why)) {
        if (g.planning) g.planning->dependent = true;
        const uint8_t band = b->band;
        LayerEval tip = [f, addr, band, spec](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
            uint8_t now[kSlotBytes] = {}, under[kSlotBytes] = {};
            store_effective(addr, f.bytes, now);
            below_band(band, addr, f.bytes, under);
            int32_t n = 0;
            if (std::memcmp(now, under, f.bytes) == 0) return std::memcpy(out, below, 4), true;  // the registry changes nothing here
            if (!row_number(spec, as_double(decode(f, now)), &n)) return *why = "the tooltip row's number cannot be shown in its format", false;
            std::memcpy(out, &n, 4);
            return true;
        };
        put_at(b, s.kind, s.id, -1, -1, s.addr, 4, std::move(tip));
        return;
    }
    if (!s.absent || !spec.add) return;
    std::vector<LiveSlot> slots = {{addr, static_cast<uint8_t>(f.bytes)}};
    if (!add_row(b, addr, f, spec, &slots) || slots.size() < 2) return;
    fields_target().insert_or_assign(b->ref, LiveField{b->spec, std::move(slots),
        [b, f](const std::vector<SlotBytes>& bytes, std::vector<double>*) { return std::optional<Value>(to_kiln(f, b->row ? &*b->row : nullptr, b->spec, bytes[0].data())); }});
}

void bind_band(const registry::FieldRef& fr, const registry::FieldOutcome& fo, const std::vector<const ChainRow*>& rows, uint8_t band) {
    if (rows.empty()) return;  // only older writers, or no row of this generation: nothing of the registry's here
    if (registry::declared::is_declared_name(fr.registry)) return;  // G13: a declared registry: Kiln holds its values (declared.h), no game memory
    const registry::RegistrySpec* rs = g.in->schema->registry(fr.registry);
    const bool raw = registry::is_raw_field(fr.field);
    // dev.32 R2d: a raw map key's value takes the key's spec for its kind on the entry (the chain's, else the base's)
    std::optional<FieldSpec> keyed;
    if (registry::is_map_key(fr.field) && !fo.raw_spec) keyed = map_key_spec_of(fr);
    const FieldSpec* spec = raw || registry::is_map_key(fr.field) ? (fo.raw_spec ? &*fo.raw_spec : keyed ? &*keyed : nullptr) : rs ? rs->field(fr.field) : nullptr;
    if (!spec && registry::is_map_key(fr.field)) {
        if (g.reading) g.read_absent = true;  // a key the entry does not carry reads null, as its base does
        return refuse(fr, rows, std::string("this ") + entry_word(fr.registry) + " carries no such config");
    }
    if (!spec) return refuse(fr, rows, "not a field of the schema");
    if (spec->applies == registry::Applies::Restart) return;  // the boot back-end's (S10)
    if (fr.registry == "fog" && !raw) {
        // The renderer owns these values. Startup and pack rows have not been through fog_route yet.
        const auto why = g_fog_live ? g_fog_live->refusal(fr.field, g.in->regmap.get()) : "no live fog renderer";
        if (!why.empty()) refuse(fr, rows, why);
        return;
    }
    auto b = std::make_shared<Binding>();
    b->ref = fr;
    b->band = band;
    for (const ChainRow* r : rows) b->rows.push_back(*r);
    b->spec = *spec;
    b->kind = kind_of(fr.registry);
    if (const uint32_t section = b->kind ? 0 : gd_section_of(fr.registry)) return bind_section(b, fr, fo, rows, raw, section);
    if (!b->kind) return refuse(fr, rows, "this registry has no live back-end");
    std::string guid;
    const Entry* e = find_entry(fr.registry, fr.id, &guid);
    if (!e) {
        if (b->kind == KILN_CONTENT_DROPS && !guid.empty()) {  // the game loads drop tables as it needs them
            if (g.reading) g.read_reason = "the drop table has not loaded in this world";
            else if (g.standin_mode) g.standin_tables.push_back({g.standin_mod, {fr, guid}});  // put when it loads, before its old rules
            else (g.planning ? g.planning->pending_tables : g.pending_tables).add(fr, guid);
            return;
        }
        return refuse(fr, rows, "the entry is not in this world");
    }
    b->entry = *e;
    const Schema& sc = binding_schema(b->kind);
    if (raw) {
        const Field* f = sc.find(fr.field.substr(4));
        if (!f || ((!g.reading || g.initializing_entry) && !f->writable)) return refuse(fr, rows, "the member " + fo.raw + " is not a writable member on this game build");
        return bind_scalar(b, f);
    }
    std::string reason;
    const std::string mapped = registry::generic_path(fr.field);  // attr-gear R2: a raw map key (items.configs) is its map's row
    if (g.in->regmap->mapping(fr.registry, mapped, &reason) != rmap::Mapping::Mapped) return refuse(fr, rows, reason);
    const auto rm = g.in->regmap->registries.find(fr.registry);
    if (rm == g.in->regmap->registries.end()) return refuse(fr, rows, "no regmap rows for this registry");
    const auto row = rm->second.rows.find(mapped);
    if (row == rm->second.rows.end()) return refuse(fr, rows, "no regmap row");
    b->row = row->second;
    const rmap::Row& rw = row->second;
    if (rw.backend != rmap::Backend::Live) return refuse(fr, rows, "this field has no live back-end on this game build");
    const std::string& conv = rw.conv;
    const std::string member0 = rw.paths.empty() ? std::string("?") : rw.paths[0];
    if (conv == "int" || conv == "float" || conv == "bool" || conv == "time" || conv == "enum") {
        const Field* f = rw.paths.empty() ? nullptr : sc.find(rw.paths[0]);
        // refl.cpp exposes a one-scalar struct (GemSlotOverride {isSet}) at its parent path.
        constexpr std::string_view flag = ".isSet";
        if (!f && conv == "bool" && !rw.paths.empty() && rw.paths[0].ends_with(flag)) {
            const Field* flat = sc.find(rw.paths[0].substr(0, rw.paths[0].size() - flag.size()));
            if (flat && flat->vt == KILN_CV_BOOL) f = flat;
        }
        if (!f) return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, member0);
        if ((!g.reading || g.initializing_entry) && !f->writable)
            return refuse_mapping(fr, rows, "the game's value of this field is not writable on this game build", member0);
        bind_scalar(b, f);
        // attr-gear: a member an item's tooltip row shows (launch.speed, arrowSpeed): the row follows it
        if (b->kind == KILN_CONTENT_ITEMS && conv == "float")
            if (const auto rs = field_row(b, rm->second, rw); rs && fields_target().count(b->ref)) follow_row(b, b->entry.addr + f->offset, *f, *rs);
        return;
    }
    const bool writing = !g.reading || g.initializing_entry;
    if (conv == "flags") {  // a bitmask of the game's enum (loot.rarities)
        const Field* f = rw.paths.size() == 1 ? sc.find(rw.paths[0]) : nullptr;
        if (!f) return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, member0);
        if (f->enum_kind != KILN_CONTENT_FLAGS || !f->en)
            return refuse_mapping(fr, rows, std::string("the game's value of this field is not a bitmask on this game build") + kMappingUpdate, member0);
        if (writing && !f->writable) return refuse_mapping(fr, rows, "the game's value of this field is read-only on this game build", member0);
        return bind_flags(b, f);
    }
    if (conv == "flag") {  // one named bit of a bitmask, a bool (creatures.tameable)
        const Field* f = rw.paths.size() == 1 ? sc.find(rw.paths[0]) : nullptr;
        if (!f) return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, member0);
        if (f->enum_kind != KILN_CONTENT_FLAGS || !f->en)
            return refuse_mapping(fr, rows, std::string("the game's value of this field is not a bitmask on this game build") + kMappingUpdate, member0);
        if (writing && !f->writable) return refuse_mapping(fr, rows, "the game's value of this field is read-only on this game build", member0);
        // creatures.tameable: setting the bit asks for the pet interaction sequence of the same Wildlife (G7's census)
        const Field* req = nullptr;
        std::string req_why;
        if (fr.registry == "creatures" && fr.field == "tameable") {
            req = sc.find("Wildlife.tamingPetInteractionSequence");
            req_why = "the game cannot tame it: its template has no pet interaction sequence (and no Animal component), so the "
                      "game never offers the petting that counts a taming step nor makes it a farm animal; tameable stays false";
            if (!req && writing) return refuse_mapping(fr, rows, "the pet interaction sequence a tameable animal needs is missing on this game build", member0);
        }
        return bind_flag(b, b->kind, b->entry.id, index_of(b->kind, f), b->entry.addr + f->offset, *f, req ? b->entry.addr + req->offset : 0, req, req_why);
    }
    if (conv == "ref" && rw.paths.size() == 2 && !b->spec.ref.empty() && b->kind == KILN_CONTENT_ITEMS) {
        // spells-registry-builder (32.37), items.ability: [the 32-bit id, the reference] in one of the item's lists (its sequence
        // entry), resolved through kiln.gamedata's item paths; the id follows the reference
        GdValueSlot id, ref;
        std::string w1, w2;
        if (!gd_item_config_slot(b->entry, rw.paths[0], &id, &w1) || !gd_item_config_slot(b->entry, rw.paths[1], &ref, &w2)) {
            if (id.absent || ref.absent) return (void)fail(b, "the item has none of it (" + (w1.empty() ? w2 : w1) + ")");
            return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, member0);
        }
        if (id.f.bytes != 4 || ref.f.bytes != 16 || !(ref.f.ref || ref.f.vt == KILN_CV_GUID))
            return refuse_mapping(fr, rows, std::string("the game's values of this field are not an id and a reference on this game build") + kMappingUpdate, member0);
        if (writing && (!id.f.writable || !ref.f.writable)) return refuse_mapping(fr, rows, "the game's value of this field is read-only on this game build", member0);
        return bind_ref_pair(b, id, ref);
    }
    if (conv == "ref" && rw.paths.size() == 1 && !b->spec.ref.empty()) {  // one reference member (creatures.favoriteBait)
        const Field* f = sc.find(rw.paths[0]);
        if (!f) return refuse_mapping(fr, rows, std::string("the game's value of this field is missing on this game build") + kMappingUpdate, member0);
        if (f->bytes != 16 || !(f->ref || f->vt == KILN_CV_GUID))
            return refuse_mapping(fr, rows, std::string("the game's value of this field is not a 16-byte reference on this game build") + kMappingUpdate, member0);
        if (writing && !f->writable && b->kind != KILN_CONTENT_ITEMS) return refuse_mapping(fr, rows, "the game's value of this field is read-only on this game build", member0);
        // spells-registry-builder (32.37): an item's reference member (items.placedTemplate) is read-only in kiln.content's flat item
        // schema; kiln.gamedata's item paths write it (as item rules do)
        if (writing && !f->writable && b->kind == KILN_CONTENT_ITEMS) {
            GdValueSlot gs;
            std::string gw;
            if (gd_item_config_slot(b->entry, rw.paths[0], &gs, &gw) && gs.f.writable && gs.f.bytes == 16)
                return bind_ref(b, gs.kind, gs.id, gs.field, gs.addr, gs.f, nullptr);
            return refuse_mapping(fr, rows, "the game's value of this field is read-only on this game build", member0);
        }
        return bind_ref(b, b->kind, b->entry.id, index_of(b->kind, f), b->entry.addr + f->offset, *f,
                        fr.registry == "creatures" && fr.field == "favoriteBait" ? &bait_check : nullptr);
    }
    if (conv == "optionalEnum") {  // [the switch, the enum] (loot.fixedRarity)
        const Field* sw = rw.paths.size() == 2 ? sc.find(rw.paths[0]) : nullptr;
        const Field* en = rw.paths.size() == 2 ? sc.find(rw.paths[1]) : nullptr;
        const std::string both = rw.paths.size() == 2 ? rw.paths[0] + " and " + rw.paths[1] : member0;
        if (!sw || !en) return refuse_mapping(fr, rows, std::string("a game value of this field is missing on this game build") + kMappingUpdate, both);
        if (sw->vt != KILN_CV_BOOL || en->enum_kind != KILN_CONTENT_ENUM || !en->en)
            return refuse_mapping(fr, rows, std::string("the game's values of this field are not a switch and an enum on this game build") + kMappingUpdate, both);
        if (writing && (!sw->writable || !en->writable))
            return refuse_mapping(fr, rows, "a game value of this field is read-only on this game build", both);
        return bind_optional_enum(b, sw, en);
    }
    if (conv == "formula") {
        std::vector<const Field*> in;
        for (const std::string& p : rw.paths) {
            const Field* f = sc.find(p);
            if (!f) return refuse_mapping(fr, rows, std::string("a game value this field's formula reads is missing on this game build") + kMappingUpdate, p);
            in.push_back(f);
        }
        if (in.empty() || !registry::formulas::known(rw.formula)) return refuse(fr, rows, "unknown formula " + rw.formula);
        return bind_formula(b, in);
    }
    if (conv == "list" && b->kind == KILN_CONTENT_RECIPES && (fr.field == "inputs" || fr.field == "outputs"))
        return bind_recipe_list(b, fr.field == "inputs" ? KILN_CONTENT_INPUTS : KILN_CONTENT_OUTPUTS);
    if (conv == "inventoryWalk" && b->kind == KILN_CONTENT_DROPS) return bind_drops(b, fo);
    if (conv == "refList" && b->kind == KILN_CONTENT_ITEMS && fr.field == "perks") return bind_perks(b);
    if (conv == "impactConfig" && b->kind == KILN_CONTENT_ITEMS && !rw.paths.empty())
        return bind_impact(b, rw.paths[0] + "." + config_path(rw.config), field_row(b, rm->second, rw));
    if (conv == "configMap" && b->kind == KILN_CONTENT_ITEMS && rw.paths.size() == 1) {
        // attr-gear R2 (items.configs): one key of the raw map, typed by the key's kind (on the item, else as composition gave it to a
        // key the item lacks); a key the item lacks is added (R1), with the equipment config's tooltip row (gear_rows.g.h)
        std::string map, key;
        if (!registry::map_key_of(fr.field, &map, &key)) return refuse(fr, rows, "a raw map is edited one key at a time");
        if (b->spec.read_only) return refuse(fr, rows, "this config is read, never written, in the raw map");
        // lane modattr-equip: a mod attribute's id is that attribute's bonus on the item (Kiln's value, applied from equipment), no game config
        if (const uint32_t attribute = mod_bonus_key(fr.registry, map, key)) return bind_mod_bonus(b, attribute);
        return bind_impact(b, rw.paths[0] + "." + key, gear_row_spec(key));
    }
    if (conv == "tooltipRow" && b->kind == KILN_CONTENT_ITEMS) {  // attr-gear: a tooltip row alone (items.attackSpeedShown)
        if (const auto rs = spec_of_row(rw, true)) return bind_row(b, *rs);
        return refuse_mapping(fr, rows, std::string("the field's tooltip row is not mapped on this game build") + kMappingUpdate, member0);
    }
    if (conv == "actionSpeed" && b->kind == KILN_CONTENT_ITEMS) return bind_action_speed(b);  // attr-gear: Kiln's value, kiln.combat holds it
    if (conv == "unlock" && b->kind == KILN_CONTENT_RECIPES) return bind_unlock(b);
    if (conv == "toolWear" && b->kind == KILN_CONTENT_ITEMS) return bind_tool_wear(b);  // G11b: Kiln's value, kiln.items holds it
    refuse(fr, rows, "the live back-end does not write " + conv + " fields yet");
}

// The Gate (DESIGN 3.2, owner answer Q1): a field's generation-0 rows are one evaluated layer in the registry band (over the
// packs, below code: exactly as before the Gate), its generation-1 rows another in the stack band (over everything below,
// code included). A field with no generation-1 row binds as before, row for row.
void bind(const registry::FieldRef& fr, const registry::FieldOutcome& fo) {
    const std::vector<const ChainRow*> all = registry_rows(fo);
    if (all.empty()) return;  // only older writers: nothing of the registry's
    std::vector<const ChainRow*> rows[2];
    for (const ChainRow* r : all) rows[r->generation ? 1 : 0].push_back(r);
    bind_band(fr, fo, rows[0], 0);
    bind_band(fr, fo, rows[1], 1);
}

void put_all() {
    ++g.bind_epoch;
    store_drop_owner(registry_owner());
    g.pending_tables.clear();
    g.table_fields.clear(), g.table_addrs.clear();
    g.fields.clear();
    g.ordinal = 0;
    const std::set<std::string> appended = std::move(g.drop_appended);
    g.drop_appended.clear();
    g.link_removed.clear(), g.link_drops.clear(), g.link_layered.clear();  // G6b: every binding puts its links again
    g.cfg_adds.clear(), g.row_adds.clear(), g.add_layered.clear();  // attr-gear R1: every binding puts its adds again
    for (const auto& [fr, fo] : g.in->result.fields) bind(fr, fo);
    for (const std::string& t : appended)  // G6b: no binding appends to it any more: its appended stacks come off
        if (!g.drop_appended.count(t)) g.drop_refresh.insert(t);
}

// G6b: the tables whose appended stacks kiln.content makes again (registry_entries.h nc_drop_appends_refresh: their root group
// built again with the registry's appends now, the old rules and the registry's layers put over the stacks the game reads then,
// registry_live_table), on the world thread at a publish
void refresh_drop_appends() {
    if (g.drop_refresh.empty()) return;
    const std::set<std::string> tables = std::move(g.drop_refresh);
    g.drop_refresh.clear();
    if (!nc_drop_appends_refresh) return;
    const Registry& D = reg(KILN_CONTENT_DROPS);
    std::vector<Entry> found;
    for (const std::string& t : tables)
        if (const Entry* e = D.lookup(t)) found.push_back(*e);
    for (const Entry& e : found) nc_drop_appends_refresh(e);
    if (found.empty()) return;
    std::string err;
    store_flush(&err);
    if (!err.empty()) LOGW("registry (live): drop tables' appended stacks: %s", err.c_str());
}
// review-j3c: a package taken out of a world keeps its restart fields as the start's boot back-end wrote them, until the next start
// (the documented limit): whether a field is one, and the words kiln.log, the refusal row and registry.json "replay" give for a
// package taken out (Result::stand_ins_out), which say what of it stays
bool restart_field(const registry::Schema& schema, const registry::FieldRef& ref, const registry::FieldOutcome& fo) {
    const registry::RegistrySpec* rs = schema.registry(ref.registry);
    const registry::FieldSpec* f = registry::is_raw_field(ref.field) ? (fo.raw_spec ? &*fo.raw_spec : nullptr) : rs ? rs->field(ref.field) : nullptr;
    return f && f->applies == registry::Applies::Restart;
}
bool restart_field(const registry::FieldRef& ref, const registry::FieldOutcome& fo) {
    return restart_field(*g.in->schema, ref, fo);
}
std::string standin_out_text(const std::string& mod, const std::string& why) {
    size_t restart = 0;
    for (const auto& [ref, fo] : g.in->result.fields)
        if (std::any_of(fo.chain.begin(), fo.chain.end(), [&](const ChainRow& c) { return c.stand_in && c.mod == mod; }) && restart_field(ref, fo)) ++restart;
    if (!restart) return why + "; nothing of the package is replayed (a package is replayed whole or not at all)";
    return why + "; none of its live values is replayed in this world (a package is replayed whole or not at all); its " + std::to_string(restart) +
           " restart field(s) keep what this start wrote until the next start, which judges the package again";
}
// review-j3c: taking a package's layers off a world already running with them (a drop table loaded later refused it) changes what
// players hold, so it is judged as any write is (saves.h), from the package's values back to the ones under them: a refusal, or a
// lowered max stack where Kiln's stack guard cannot go on, keeps them (false, *why). `refs`: the fields of the call that failed,
// not in the game yet. true: safe, the guard on where a lowered max stack needed it.
bool withdrawal_safe(const std::string& mod, const std::vector<registry::FieldRef>& refs, std::string* why) {
    for (const auto& [ref, field] : g.standin_fields) {
        if (std::find(refs.begin(), refs.end(), ref) != refs.end()) continue;
        const auto fo = g.in->result.fields.find(ref);
        if (fo == g.in->result.fields.end()) continue;
        std::vector<ChainRow> st;
        for (const ChainRow& c : fo->second.chain)
            if (c.kind == registry::WriterKind::Registry && c.stand_in && c.mod == mod) st.push_back(c);
        if (st.empty()) continue;
        const Value under = registry::saves::before_registry(fo->second);
        Value written;
        if (!registry::evaluate(st, under, field.spec, &written, why)) return false;
        const auto v = registry::saves::judge(ref.registry, ref.field, written, under);
        if (!v) continue;
        if (v->decision == registry::saves::Decision::Refuse) return *why = ref.text() + " " + v->text, false;
        if (v->decision != registry::saves::Decision::Guard) continue;
        std::string w;
        const auto guard = v->guard == registry::saves::GuardKind::Level ? g_registry_level_guard : g_registry_stack_guard;
        if (guard && guard(&w)) continue;
        std::string text = v->unguarded;
        if (const size_t at = text.rfind("; this edit was not applied"); at != std::string::npos) text.erase(at);
        return *why = ref.text() + " " + text + (w.empty() ? "" : " (" + w + ")"), false;
    }
    return true;
}

// J3c: one replayed package's stand-in layers on `refs` (its live fields; restart fields are the boot back-end's and bind skips
// them), whole or not at all: a field of it refused (its saves check, a field or entry this world lacks, a value that does not
// convert) takes every layer of the package off, and the package is out of this world (standin_out, a refusal row, kiln.log).
// `later`: a drop table the world loads after its begin, with the package's other values in the game already: their withdrawal
// is judged first (withdrawal_safe), and where it is not safe the package stays and only that table is not replayed (review-j3c).
void put_package(const std::string& mod, const std::vector<registry::FieldRef>& refs, bool later = false) {
    if (g.standin_out.count(mod)) return;
    g.standin_put.clear();
    g.standin_mode = true, g.standin_mod = mod, g.standin_fail.clear();
    for (const registry::FieldRef& ref : refs) {
        const auto it = g.in->result.fields.find(ref);
        if (it != g.in->result.fields.end()) bind(ref, it->second);
        if (!g.standin_fail.empty()) break;
    }
    g.standin_mode = false, g.standin_mod.clear();
    if (g.standin_fail.empty()) return;
    if (std::string held; later && !withdrawal_safe(mod, refs, &held)) {
        store_drop_many(standin_owner(mod), g.standin_put);
        for (const registry::FieldRef& ref : refs) g.standin_fields.erase(ref), g.standin_kept_out.insert({mod, ref});
        std::string& text = g.standin_partial[mod];
        text += (text.empty() ? "" : "; ") + g.standin_fail + "; the package stays replayed in this world as its load put it (taking it off now: " + held +
                "), and this drop table keeps its own values in this world";
        LOGW("registry (live): effect replay: %s: %s", mod.c_str(), text.c_str());
        g.standin_fail.clear();
        return;
    }
    store_drop_owner(standin_owner(mod));
    for (auto it = g.standin_fields.begin(); it != g.standin_fields.end();) {
        const auto fo = g.in->result.fields.find(it->first);
        const bool mine = fo != g.in->result.fields.end() && std::any_of(fo->second.chain.begin(), fo->second.chain.end(),
                                                                         [&](const ChainRow& c) { return c.stand_in && c.mod == mod; });
        it = mine ? g.standin_fields.erase(it) : std::next(it);
    }
    std::erase_if(g.standin_tables, [&](const auto& p) { return p.first == mod; });
    g.standin_out[mod] = standin_out_text(mod, g.standin_fail);
    LOGW("registry (live): effect replay: %s is refused in this world: %s", mod.c_str(), g.standin_out[mod].c_str());
    g.standin_fail.clear();
}

// review-j3c: the replayed packages of `by` in the plan's order (RegistryLive::mods: the stand-ins first, in the journal's order,
// as the registry composed them), so a later package's layer stands above an earlier one's on a field both write
std::vector<std::string> plan_order(const std::map<std::string, std::vector<registry::FieldRef>>& by) {
    std::vector<std::string> out;
    for (const registry::ModInput& m : g.in->mods)
        if (by.count(m.id) && std::find(out.begin(), out.end(), m.id) == out.end()) out.push_back(m.id);
    for (const auto& [mod, refs] : by)
        if (std::find(out.begin(), out.end(), mod) == out.end()) out.push_back(mod);
    return out;
}

// J3c: every replayed package's stand-ins, at a world's begin, before its packs apply (so a pack's op is computed on them). The
// last world's come off first. A drop table the world has not loaded gets its stand-ins when it loads, before its old rules
// (registry_live_table_stand_ins).
void put_stand_ins() {
    ++g.bind_epoch;
    for (const auto& [mod, o] : g.standin_owners) store_drop_owner(o);
    g.standin_fields.clear(), g.standin_out.clear(), g.standin_tables.clear();
    g.standin_partial.clear(), g.standin_kept_out.clear();
    g.standin_ordinal = 0;
    if (!g.in || g.in->prepare) return;
    std::map<std::string, std::vector<registry::FieldRef>> by;
    for (const auto& [ref, fo] : g.in->result.fields)
        for (const ChainRow& c : fo.chain)
            if (c.kind == registry::WriterKind::Registry && c.stand_in) {
                auto& refs = by[c.mod];
                if (refs.empty() || refs.back() != ref) refs.push_back(ref);
            }
    for (const std::string& mod : plan_order(by)) put_package(mod, by[mod]);
    if (!by.empty() && registry_live_after_stand_ins) registry_live_after_stand_ins();  // G6: newcontent's clones of stood-in items
}

bool absolute_row(const ChainRow& r) {
    return r.list == registry::ListOp::None ? r.op.set : r.list == registry::ListOp::Clear || r.list == registry::ListOp::Replace;
}

std::string layer_mod_of(const Layer& l) {
    if (!l.mod.empty()) return l.mod;
    const std::string label = owner_label(l.owner);
    if (label.rfind("blocks:", 0) == 0) {
        static constexpr size_t kFrom = sizeof "blocks:" - 1;
        return label.substr(kFrom, label.find(':', kFrom) - kFrom);
    }
    for (const char* p : {"pack ", "mod ", "boot:", "bootpack:"})
        if (label.rfind(p, 0) == 0) return label.substr(std::strlen(p));
    return {};
}

// registry-followups 1: a code writer's row in Kiln words. kiln.content's own calls (set, set_stacks, set_ref, kiln.gamedata's
// values) describe their layer as "<owner's label>: <registry or section> <the entry's game name>.<the game's member or list>"
// (the rehearsal's "owner 67: items Material_T1_Wood_Logs.maxStackSize", EMF's big_stacks); the store and kiln.log's conflict
// lines keep that. The report names "<who>: <Kiln place>" instead: the mod the owner's label gives, else the core's id of the
// owner ("emf:big_stacks"; a Kiln.Host owner's "mod:<id>" is that mod), else the label. A source the mod chose itself
// (Content.Apply's own label, a file and the selector it wrote) is the mod's wording and stays.
void name_code_writer(ChainRow& row, const Layer& layer, const Slot& slot, const registry::FieldRef& ref) {
    const std::string label = owner_label(layer.owner);
    const std::string head = label + ": ";
    if (layer.source.rfind(head, 0) != 0) return;
    // the entry: a kiln.content slot carries its registry's kind; a kiln.gamedata value slot (an item's config value, which
    // items.manaCost and items.staminaCost write) carries a gamedata kind and the item's own id (review: its row kept the game's
    // item and member names)
    const uint32_t kind = slot.kind >= KILN_CONTENT_ITEMS && slot.kind <= KILN_CONTENT_RANDOM_LOOT ? slot.kind : kind_of(ref.registry);
    const Entry* e = kind ? reg(kind).get(slot.id) : nullptr;
    // dev.32: a gamedata-section registry's entry (a creature's template, an arsenal, a perk), by the Kiln id's GUID
    Entry gd_entry;
    if (!e && g.in)
        if (const uint32_t section = gd_section_of(ref.registry))
            if (const auto it = g.in->ids.find(ref.registry + "|" + ref.id);
                gd_section_entry(section, it != g.in->ids.end() ? lower(it->second) : std::string(), slot.id, &gd_entry) && gd_entry.id == slot.id)
                e = &gd_entry;
    const std::string rest = layer.source.substr(head.size());
    const size_t space = rest.find(' ');
    if (!e || e->name.empty() || space == std::string::npos || space == 0 || rest.compare(space + 1, e->name.size(), e->name) != 0 ||
        rest.size() <= space + 1 + e->name.size() + 1 || rest[space + 1 + e->name.size()] != '.')
        return;  // not kiln.content's own wording of this entry
    std::string who = row.mod;
    if (who.empty() && g.in && g.in->owner_name) {
        auto it = g.owner_names.find(layer.owner);
        if (it == g.owner_names.end()) {
            std::string id = g.in->owner_name(layer.owner);
            if (!id.empty()) it = g.owner_names.emplace(layer.owner, std::move(id)).first;
        }
        if (it != g.owner_names.end()) {
            who = it->second;
            if (who.rfind("mod:", 0) == 0 && who.size() > 4) row.mod = who = who.substr(4);
        }
    }
    if (who.empty()) who = label;
    row.who = who + ": " + ref.text();
}

// sfi R3: the run-time writers kiln.assets' records prove (registry/runtime_writes.h). The records are asked for once per
// report, on the first row that needs a name.
static_assert(std::is_same_v<SlotBytes, registry::RuntimeBytes>, "a slot's bytes are what runtime_writes.h explains");
const registry::RuntimeWrites& runtime_writes() {
    if (!g.runtime_asked) {
        g.runtime_asked = true;
        g.runtime = g.in && g.in->runtime_writes ? registry::RuntimeWrites(g.in->runtime_writes()) : registry::RuntimeWrites();
    }
    return g.runtime;
}
// The named writers of a field whose game bytes `held` differ from what Kiln expected (`expected` of the bytes with the
// recorded writes taken back), as writer rows in write order; empty: the records do not prove it.
ChainRow runtime_row(const std::string& writer, Value v) {
    ChainRow row;
    row.kind = registry::WriterKind::Runtime;
    row.who = writer;
    if (v.kind == Value::List) row.list = registry::ListOp::Replace, row.list_values = v.list;
    else row.op.set = true, row.op.value = v;
    row.after = std::move(v);
    return row;
}
std::vector<ChainRow> runtime_rows(const LiveField& field, const std::vector<SlotBytes>& held,
                                   const std::function<bool(const std::vector<SlotBytes>&)>& expected) {
    std::vector<registry::RuntimeSlot> slots;
    for (const LiveSlot& s : field.slots) slots.push_back({s.addr, s.size});
    std::vector<ChainRow> rows;
    for (const registry::RuntimeStep& step : runtime_writes().explain(slots, held, expected)) {
        auto v = field.decode(step.bytes, nullptr);
        if (!v) return {};
        rows.push_back(runtime_row(step.writer, std::move(*v)));
    }
    return rows;
}
std::string runtime_names(const std::vector<ChainRow>& rows) {
    std::string s;
    for (size_t i = 0; i < rows.size(); ++i) s += (i == 0 ? "" : i + 1 == rows.size() ? " and " : ", ") + rows[i].who;
    return s;
}

struct EntryRefHash {
    size_t operator()(const registry::EntryRef& e) const noexcept {
        size_t h = std::hash<std::string>{}(e.registry);
        h ^= std::hash<std::string>{}(e.id) + 0x9e3779b97f4a7c15ull + (h << 6) + (h >> 2);
        return h;
    }
};
using EntryRefSet = std::unordered_set<registry::EntryRef, EntryRefHash>;

// Replay the store's writes as whole field values. A pack or code call can write several slots
// of the same list or formula, so apply all its slots before decoding that writer's row.
void live_row(registry::Result& r, const registry::FieldRef& ref, const LiveField& field, const EntryRefSet& added_entries) {
    // kiln_wrote: what Kiln last wrote into each slot (the store's current bytes; the game's bytes where the store holds none);
    // kiln_last: the same, but Kiln's own last write for a slot another writer took (the store's current bytes are then
    // that writer's): what a run-time writer is named over (sfi R3)
    std::vector<SlotBytes> bytes(field.slots.size()), effective(field.slots.size()), kiln_wrote(field.slots.size()),
        kiln_last(field.slots.size());
    struct Write {
        size_t slot;
        SlotBytes bytes;
    };
    struct Writer {
        ChainRow row;
        std::vector<Write> writes;
    };
    std::map<std::tuple<uint64_t, KilnOwner, std::string>, Writer> writers;
    std::vector<Write> applied, stacked;  // the registry band's bytes (generation-0 rows), the stack band's (generation-1 rows)
    std::vector<Write> standin;  // J3c: a replayed package's stand-in layers, below every pack
    bool blocked = false;
    bool late = false;  // the game's bytes of a slot are not what Kiln last wrote there, and no flush has seen it yet
    for (size_t i = 0; i < field.slots.size(); ++i) {
        const auto [addr, size] = field.slots[i];
        if (!rd(addr, effective[i].data(), size)) return;
        Slot slot;
        if (!store_slot_copy(addr, &slot) || slot.n != size) {
            bytes[i] = effective[i];
            kiln_wrote[i] = effective[i];
            kiln_last[i] = effective[i];
            continue;
        }
        std::memcpy(bytes[i].data(), slot.original, size);
        std::memcpy(kiln_wrote[i].data(), slot.current, size);
        std::memcpy(kiln_last[i].data(), slot.foreign ? slot.foreign_was : slot.current, size);
        late = late || (!slot.foreign && std::memcmp(effective[i].data(), slot.current, size) != 0);
        for (const Layer& layer : slot.layers) {
            Write write{i, {}};
            std::memcpy(write.bytes.data(), layer.bytes, size);
            if (is_registry_layer_seq(layer.seq)) {
                if (slot.foreign) blocked = true;
                else (is_stack_seq(layer.seq) ? stacked : applied).push_back(write);
                continue;
            }
            if (is_standin_seq(layer.seq)) {
                standin.push_back(write);
                continue;
            }
            auto [it, added] = writers.try_emplace({layer.seq, layer.owner, layer.source});
            Writer& writer = it->second;
            if (added) {
                writer.row.kind = layer.seq < kRegistrySeq ? registry::WriterKind::OldPack : registry::WriterKind::Code;
                writer.row.mod = layer_mod_of(layer);
                writer.row.who = layer.source;
                if (writer.row.kind == registry::WriterKind::Code) name_code_writer(writer.row, layer, slot, ref);
            }
            writer.writes.push_back(write);
        }
    }
    std::vector<double> formula_inputs;
    auto result = field.decode(effective, &formula_inputs);
    if (!result) return;
    auto slots_equal = [&](const std::vector<SlotBytes>& a, const std::vector<SlotBytes>& b) {
        for (size_t i = 0; i < field.slots.size(); ++i)
            if (std::memcmp(a[i].data(), b[i].data(), field.slots[i].size) != 0) return false;
        return true;
    };
    // what kiln.content holds as the original of each slot (the game's value before any Kiln layer): what a data-pack op of code
    // was computed on (registry-followups 3)
    std::optional<Value> original_decoded;
    const bool orig_eq_eff = slots_equal(bytes, effective);
    if (!orig_eq_eff) original_decoded = field.decode(bytes, nullptr);
    const std::optional<Value>& original = orig_eq_eff ? result : original_decoded;
    bool bytes_mutated = false;
    auto record = [&](Writer& writer) {
        for (const Write& write : writer.writes) bytes[write.slot] = write.bytes;
        if (!writer.writes.empty()) bytes_mutated = true;
        auto value = field.decode(bytes, nullptr);
        if (!value) return false;
        ChainRow& row = writer.row;
        row.after = std::move(*value);
        if (row.after.kind == Value::List) {
            row.list = registry::ListOp::Replace;
            row.list_values = row.after.list;
        } else {
            row.op.set = true;
            row.op.value = row.after;
        }
        return true;
    };
    registry::FieldOutcome& fo = r.fields.at(ref);
    std::vector<ChainRow> chain;
    for (const ChainRow& c : fo.chain)
        if (c.kind != registry::WriterKind::Registry && c.kind != registry::WriterKind::Check && c.kind != registry::WriterKind::OldPack && c.kind != registry::WriterKind::Code) chain.push_back(c);
    // The drift probe (drift.h): the game's value just before Kiln's first write in this world (the slots' originals, before
    // any pack) against what the stage read and the writers Kiln knows below the packs (archive packages, old boot patches).
    // A difference no known writer explains is a best-effort row, never a refusal. An entry a mod added is Kiln's own clone;
    // an entry an old boot document wrote holds Kiln's own patch, which many of its paths have no row to explain (a formula's
    // input, an element of a list of structs, "[*]" over a registry's elements): never another loader's change there.
    bool drift = false;
    std::string drift_was, drift_now, drift_named;
    const registry::EntryRef entry{ref.registry, ref.id};
    const bool added = added_entries.count(entry) != 0;
    if (!added && fo.base.kind != Value::None && !g.boot_written.count(entry)) {
        const Value expected = chain.empty() ? fo.base : chain.back().after;
        if (original && !(*original == expected)) {
            const Value& observed = *original;
            drift_was = registry::report_value_text(expected);
            drift_now = registry::report_value_text(observed);
            drift = true;
            // sfi R3: a ShroudForge package of kiln mode wrote it at run time, when kiln.assets' records prove it (its writes
            // taken back give what the stage read): its named rows instead of the best-effort one
            std::vector<ChainRow> named = runtime_rows(field, bytes, [&](const std::vector<SlotBytes>& undone) {
                const auto v = field.decode(undone, nullptr);
                return v && *v == expected;
            });
            if (!named.empty()) {
                drift_named = runtime_names(named);
                for (ChainRow& row : named) chain.push_back(std::move(row));
            } else {
                ChainRow row;
                row.kind = registry::WriterKind::Drift;
                row.who = registry::drift_who(g.suspects);
                if (observed.kind == Value::List) row.list = registry::ListOp::Replace, row.list_values = observed.list;
                else row.op.set = true, row.op.value = observed;
                row.after = observed;
                chain.push_back(std::move(row));
            }
        }
    }
    // J3c: a replayed package's stand-in rows stand where its archive value stood, below every pack (content.h kStandInSeq): its
    // layers' bytes, then the packs over them. A package taken out of this world (standin_out) has no layers and no rows.
    std::vector<const ChainRow*> standin_rows;
    for (const ChainRow& c : fo.chain)
        if (c.kind == registry::WriterKind::Registry && c.stand_in && !g.standin_out.count(c.mod)) standin_rows.push_back(&c);
    int standin_at = -1;
    if (!standin.empty() && !standin_rows.empty()) {
        for (const Write& write : standin) bytes[write.slot] = write.bytes;
        bytes_mutated = true;
        const auto v = field.decode(bytes, nullptr);
        // in the plan's order (put_stand_ins): the last one's value is the one the bytes hold, each earlier one's its own (review-j3c)
        for (const ChainRow* c : standin_rows) chain.push_back(*c);
        if (v) chain.back().after = *v;
        standin_at = static_cast<int>(chain.size()) - 1;
    }
    auto next = writers.begin();
    const ChainRow* pack = nullptr;
    for (; next != writers.end() && next->second.row.kind == registry::WriterKind::OldPack; ++next) {
        if (record(next->second)) {
            pack = &next->second.row;
            chain.push_back(*pack);
        }
    }
    if (standin_at >= 0 && pack) {
        const ChainRow& st = chain[static_cast<size_t>(standin_at)];
        registry::Line line;
        line.field = ref, line.winner = pack->who, line.loser = st.mod, line.kind = registry::LineKind::Overridden;
        line.text = ref.text() + ": " + pack->who + "'s value " + registry::report_value_text(pack->after) + " lies over the replayed value of " + st.mod +
                    " (" + registry::report_value_text(st.after) + "): a data pack's value lies above a ShroudForge or EML package's, as it lay over the "
                    "package's own archive value (its relative changes are computed on it)";
        r.lines.push_back(std::move(line));
    }
    std::optional<Value> below_decoded;
    if (bytes_mutated) below_decoded = field.decode(bytes, nullptr);
    const std::optional<Value>& below = bytes_mutated ? below_decoded : original;
    const bool skipped = blocked && applied.empty();
    const ChainRow* first_reg = nullptr;
    if (!skipped && below) {
        Value v = *below;
        for (const ChainRow& c : fo.chain)
            if ((c.kind == registry::WriterKind::Registry || c.kind == registry::WriterKind::Check) && c.generation == 0 && !c.stand_in) {
                Value next;
                std::string why;
                if (!registry::evaluate({c}, v, field.spec, &next, &why)) {
                    refuse_rows(ref, c.mod, c.source, c.stage, c.n, why);
                    continue;
                }
                v = std::move(next);
                if (!first_reg) first_reg = &c;
                chain.push_back(c);
                chain.back().after = v;
            }
        if (!applied.empty()) {
            for (const Write& write : applied) bytes[write.slot] = write.bytes;
            bytes_mutated = true;
        }
        if (first_reg) {
            if (slots_equal(bytes, effective)) chain.back().after = *result;
            else if (auto after = field.decode(bytes, nullptr)) chain.back().after = std::move(*after);
            if (pack && pack->mod != first_reg->mod && !(*below == fo.base)) {
                const std::string place = ref.text(), was = registry::report_value_text(*below), now = registry::report_value_text(chain.back().after);
                registry::Line line;
                line.field = ref, line.winner = first_reg->mod, line.loser = pack->who;
                if (absolute_row(*first_reg)) {
                    line.kind = registry::LineKind::Overridden;
                    line.text = place + ": " + first_reg->mod + " sets " + now + " over " + pack->who + "'s " + was + " (the later one wins)";
                } else {
                    line.kind = registry::LineKind::ComposedOn;
                    line.text = place + ": " + first_reg->mod + "'s change composed on " + pack->who + "'s value: " + was + " -> " + now;
                }
                r.lines.push_back(std::move(line));
            }
            if (drift) {
                const std::string place = ref.text(), now = registry::report_value_text(chain.back().after);
                registry::Line line;
                line.field = ref, line.winner = first_reg->mod;
                line.kind = absolute_row(*first_reg) ? registry::LineKind::Overridden : registry::LineKind::ComposedOn;
                if (!drift_named.empty()) {  // sfi R3: named from kiln.assets' write records
                    line.loser = drift_named;
                    line.certainty = registry::Certainty::Named;
                    line.text = place + ": " + drift_named + " changed it at run time after the stage read it (" + drift_was + " -> " +
                                drift_now + " before Kiln's first write in this world). " + first_reg->mod +
                                "'s edit applies over the game's value: " + now;
                } else {
                    line.loser = registry::drift_who(g.suspects);
                    line.certainty = registry::Certainty::BestEffort;
                    line.text = place + ": the game's value changed outside Kiln after the stage read it (" + drift_was + " -> " + drift_now +
                                " before Kiln's first write in this world) and no writer Kiln knows explains it; " + line.loser + ". " +
                                first_reg->mod + "'s edit applies over the game's value: " + now;
                }
                r.lines.push_back(std::move(line));
            }
        }
    }
    if (skipped) fo.winner = pack && below && *result == *below ? pack->who : "";
    else if (!first_reg && standin_at >= 0) fo.winner = pack ? pack->who : chain[static_cast<size_t>(standin_at)].mod;  // J3c: no registry row above
    // the registry's value, before any code layer above it (registry-followups 3)
    std::optional<Value> reg_value;
    std::string reg_mod;
    if (first_reg && !skipped && !chain.empty()) {
        reg_value = chain.back().after;
        for (auto it = chain.rbegin(); it != chain.rend() && reg_mod.empty(); ++it)
            if (it->kind == registry::WriterKind::Registry) reg_mod = it->mod;
    }
    const ChainRow* code_top = nullptr;
    for (; next != writers.end() && !is_sync_seq(std::get<0>(next->first)); ++next) {
        if (record(next->second)) {
            fo.winner = next->second.row.who;
            chain.push_back(std::move(next->second.row));
            code_top = &chain.back();
        }
    }
    // The Gate (DESIGN 3.2): generation-1 rows lie in the stack band, above code: each over the value beneath it (what the old
    // stack gave, code included), then the stack band's bytes as the store holds them
    bool any_new = false;
    const bool has_gen1 = !skipped && std::any_of(fo.chain.begin(), fo.chain.end(), [](const ChainRow& c) {
        return (c.kind == registry::WriterKind::Registry || c.kind == registry::WriterKind::Check) && c.generation != 0 && !c.stand_in;
    });
    if (has_gen1) {
        std::optional<Value> beneath_decoded;
        const Value* beneath = nullptr;
        if (slots_equal(bytes, effective)) beneath = &*result;
        else if (!bytes_mutated && original) beneath = &*original;
        else if ((beneath_decoded = field.decode(bytes, nullptr))) beneath = &*beneath_decoded;
        if (beneath) {
            Value v = *beneath;
            for (const ChainRow& c : fo.chain)
                if ((c.kind == registry::WriterKind::Registry || c.kind == registry::WriterKind::Check) && c.generation != 0 && !c.stand_in) {
                    Value next;
                    std::string why;
                    if (!registry::evaluate({c}, v, field.spec, &next, &why)) {
                        refuse_rows(ref, c.mod, c.source, c.stage, c.n, why);
                        continue;
                    }
                    v = std::move(next);
                    chain.push_back(c);
                    chain.back().after = v;
                    any_new = true;
                }
            for (const Write& write : stacked) bytes[write.slot] = write.bytes;
            if (any_new) {
                if (slots_equal(bytes, effective)) chain.back().after = *result;
                else if (auto after = field.decode(bytes, nullptr)) chain.back().after = std::move(*after);
                fo.winner = chain.back().mod;
                if (code_top) code_top = nullptr;  // code no longer has the last word: no "code wins" line below
            }
        }
    }
    // A joined client: the value its server sent lies over every edit of this game's own mods (content.h kSyncSeq)
    for (; next != writers.end(); ++next) {
        if (!record(next->second)) continue;
        const ChainRow& sent = next->second.row;
        // beneath: the last row of this game's own, not the sync's put-back of a slot only this game changed (a field in several slots)
        const auto mine = std::find_if(chain.rbegin(), chain.rend(), [](const ChainRow& c) { return c.who.rfind(kSyncPutBack, 0) != 0; });
        if (mine != chain.rend() && !(mine->after == sent.after)) {
            const std::string own = mine->mod.empty() ? mine->who : mine->mod;
            registry::Line line;
            line.field = ref, line.winner = sent.who, line.loser = own, line.kind = registry::LineKind::Overridden;
            line.text = ref.text() + ": the server's value " + registry::report_value_text(sent.after) + " lies over " + own + "'s " +
                        registry::report_value_text(mine->after) + " while this game is on that server";
            r.lines.push_back(std::move(line));
        }
        fo.winner = sent.who;
        chain.push_back(std::move(next->second.row));
        code_top = nullptr;  // code_top points into chain, and code has no last word here
    }
    // registry-followups 3: a Content.* change made by code sits above registry edits and wins (D1; services/registry.md), and
    // kiln.content computes a data-pack op it was given (mul, add, raiseOnly, ...) on the game's original value, never on what
    // the registry made of it (services/content.md). That is how BigStacks' x4 raiseOnly gave wood logs 1000 over a registry
    // pack's 2000; it stays so (what older mod sets get must not change). The report says it: one certain line.
    // Review: the value the code layer gives (its row's), never the game's value now: a write outside Kiln after it (the late
    // look's best-effort row below) is not the code's, and code that kept the registry's value replaced nothing.
    if (code_top && reg_value && !(code_top->after == *reg_value)) {
        registry::Line line;
        line.field = ref, line.winner = code_top->who, line.loser = reg_mod, line.kind = registry::LineKind::Overridden;
        line.text = ref.text() + ": " + code_top->who + " (a Content change made by code) sets " + registry::report_value_text(code_top->after) +
                    " over " + reg_mod + "'s " + registry::report_value_text(*reg_value) +
                    " (code wins over registry edits; a relative change made through Content is computed on " +
                    (added ? std::string("the entry's own value as its mod added it, ") : std::string("the game's value, ")) +
                    registry::report_value_text(original ? *original : fo.base) + ", not on the registry's)";
        r.lines.push_back(std::move(line));
    }
    // sfi R3: a ShroudForge package of kiln mode that wrote the field at run time after Kiln's layer, when kiln.assets' records
    // prove it (its writes taken back give Kiln's own last write there): its named rows instead of the best-effort one below
    std::vector<ChainRow> later_named;
    if (blocked || late)
        later_named = runtime_rows(field, effective, [&](const std::vector<SlotBytes>& undone) {
            for (size_t i = 0; i < field.slots.size(); ++i)
                if (std::memcmp(undone[i].data(), kiln_last[i].data(), field.slots[i].size) != 0) return false;
            return true;
        });
    // a slot another writer changed after Kiln's layer (the store's compare-before-write skipped Kiln's write): the same
    // best-effort row, last, with the value the game holds
    if (blocked && !later_named.empty()) {
        const std::string winner = later_named.back().who;
        for (ChainRow& row : later_named) chain.push_back(std::move(row));
        if (fo.winner.empty() || skipped) fo.winner = winner;
    } else if (late && !later_named.empty()) {
        const auto wrote = field.decode(kiln_wrote, nullptr);
        registry::Line line;
        line.field = ref, line.winner = later_named.back().who, line.certainty = registry::Certainty::Named;
        line.kind = registry::LineKind::Overridden;
        if (!chain.empty()) line.loser = chain.back().mod.empty() ? chain.back().who : chain.back().mod;
        line.text = ref.text() + ": " + runtime_names(later_named) + " changed it at run time after Kiln's last write in this world (" +
                    (wrote ? registry::report_value_text(*wrote) : std::string("?")) + " -> " + registry::report_value_text(*result) + ")";
        r.lines.push_back(std::move(line));
        fo.winner = later_named.back().who;
        for (ChainRow& row : later_named) chain.push_back(std::move(row));
    } else if (blocked) {
        ChainRow row;
        row.kind = registry::WriterKind::Drift;
        row.who = registry::drift_who(g.suspects);
        if (result->kind == Value::List) row.list = registry::ListOp::Replace, row.list_values = result->list;
        else row.op.set = true, row.op.value = *result;
        row.after = *result;
        if (fo.winner.empty() || skipped) fo.winner = row.who;
        chain.push_back(std::move(row));
    } else if (late) {
        // registry-followups 1: a write outside Kiln's store after Kiln's last write in this world (a DLL writing game memory),
        // seen by the later-writes look (late_check) before any flush of the slot has: the same best-effort row, last, and a
        // line. The game's value decides the result; nothing is refused or written back here.
        ChainRow row;
        row.kind = registry::WriterKind::Drift;
        row.who = registry::drift_who(g.suspects);
        if (result->kind == Value::List) row.list = registry::ListOp::Replace, row.list_values = result->list;
        else row.op.set = true, row.op.value = *result;
        row.after = *result;
        const auto wrote = field.decode(kiln_wrote, nullptr);
        registry::Line line;
        line.field = ref, line.winner = row.who, line.certainty = registry::Certainty::BestEffort, line.kind = registry::LineKind::Overridden;
        if (!chain.empty()) line.loser = chain.back().mod.empty() ? chain.back().who : chain.back().mod;
        line.text = ref.text() + ": the game's value changed outside Kiln after Kiln's last write in this world (" +
                    (wrote ? registry::report_value_text(*wrote) : std::string("?")) + " -> " + registry::report_value_text(*result) +
                    "), and no writer Kiln knows explains it; " + row.who;
        r.lines.push_back(std::move(line));
        fo.winner = row.who;
        chain.push_back(std::move(row));
    }
    fo.chain = std::move(chain);
    fo.result = std::move(*result);
    fo.formula_inputs = std::move(formula_inputs);
}

void late_seen();

// A write compare-before-write skipped, in Kiln words (P32): the store's own row names the game's debug and member
// names; the report names the Kiln place the slot's bound field had (slot_places, refreshed from g.fields per report).
// sfi R3: a ShroudForge package of kiln mode that wrote it at run time is named when kiln.assets' records prove it (its writes
// taken back give Kiln's last write there).
std::string skipped_text(const StoreSkipped& s) {
    const auto it = g.slot_places.find(s.addr);
    const std::string place = it != g.slot_places.end() ? it->second : "a game memory slot Kiln wrote";
    std::string who = "another writer";
    std::vector<SlotBytes> held(1);
    if (s.n && s.n <= kSlotBytes && rd(s.addr, held[0].data(), s.n)) {
        const auto steps = runtime_writes().explain({{s.addr, s.n}}, held, [&](const std::vector<SlotBytes>& undone) {
            return std::memcmp(undone[0].data(), s.was, s.n) == 0;
        });
        if (!steps.empty()) who = registry::runtime_writers_text(steps) + " at run time";
    }
    return place + " was written by " + who + " after Kiln's layer: Kiln's " + (s.revert ? "revert" : "edit") + " not applied";
}
void apply_standin_report(registry::Result& r, const registry::Schema& schema,
                          const std::map<std::string, std::string>& standin_out,
                          const std::set<std::pair<std::string, registry::FieldRef>>& standin_kept_out,
                          const std::map<std::string, std::string>& standin_partial) {
    // J3c: a replayed package out of this world has no rows on its live fields (its stand-in layers came off); the field's value is
    // what lies below the registry there, unless a registry row the live rows rebuild says otherwise. Its restart fields keep their
    // rows and values: the start's boot back-end wrote them, and they stay until the next start (review-j3c)
    for (const auto& [mod, why] : standin_out) {
        r.stand_ins_out[mod] = why;
        for (auto& [ref, fo] : r.fields) {
            if (restart_field(schema, ref, fo)) continue;
            const size_t before = fo.chain.size();
            std::erase_if(fo.chain, [&](const ChainRow& c) { return c.stand_in && c.mod == mod; });
            if (fo.chain.size() == before) continue;
            if (std::none_of(fo.chain.begin(), fo.chain.end(), [](const ChainRow& c) { return c.kind == registry::WriterKind::Registry; }))
                fo.result = registry::saves::before_registry(fo), fo.winner.clear();
        }
        registry::Refusal x;
        x.mod = mod, x.source = "replay/" + mod + ".json";
        x.reason = "effect replay: " + mod + " is refused in this world: " + why;
        r.refused.push_back(std::move(x));
    }
    // review-j3c: a package that stays in this world though a drop table loaded later refused it: that table's fields have no rows of
    // it (its layers there came off), one refusal row says why, registry.json "replay" says so
    for (const auto& [mod, ref] : standin_kept_out) {
        const auto fo = r.fields.find(ref);
        if (fo == r.fields.end()) continue;
        std::erase_if(fo->second.chain, [&](const ChainRow& c) { return c.stand_in && c.mod == mod; });
        if (std::none_of(fo->second.chain.begin(), fo->second.chain.end(), [](const ChainRow& c) { return c.kind == registry::WriterKind::Registry; }))
            fo->second.result = registry::saves::before_registry(fo->second), fo->second.winner.clear();
    }
    for (const auto& [mod, why] : standin_partial) {
        r.stand_ins_partial[mod] = why;
        registry::Refusal x;
        x.mod = mod, x.source = "replay/" + mod + ".json";
        x.reason = "effect replay: " + mod + ": " + why;
        r.refused.push_back(std::move(x));
    }
}
enum ReportTrigger : uint32_t {
    kTriggerNone = 0,
    kTriggerApply = 1u << 0,
    kTriggerTablesChanged = 1u << 1,
    kTriggerLateCheck = 1u << 2,
    kTriggerReportOwed = 1u << 3,
};
std::string report_trigger_text(uint32_t mask) {
    std::string out;
    auto add = [&](uint32_t bit, const char* name) {
        if (!(mask & bit)) return;
        if (!out.empty()) out += '+';
        out += name;
    };
    add(kTriggerTablesChanged, "tables_changed");
    add(kTriggerLateCheck, "late_check");
    add(kTriggerReportOwed, "report_owed");
    add(kTriggerApply, "apply");
    return out.empty() ? std::string("apply") : out;
}
void log_report_pass(uint32_t trigger, uint32_t tables, const std::string& late_field, size_t fields, bool async) {
    uint32_t& count = g.report_trigger_logged[trigger];
    const uint32_t seen = count;
    if (count < 5) ++count;
    const int level = seen < 5 ? KILN_LOG_INFO : KILN_LOG_DEBUG;
    std::string detail = report_trigger_text(trigger);
    if (tables > 0) detail += ", " + std::to_string(tables) + (tables == 1 ? " table" : " tables");
    if ((trigger & kTriggerLateCheck) && !late_field.empty()) detail += ", field " + late_field;
    logf(level, "registry (live): registry reads pass (%s; %zu field(s), %s)",
         detail.c_str(), fields, async ? "off-tick" : "tick");
}
uint32_t g_fog_session = 0;  // KILN_WORLD_CLIENT, independent of the hosted registry's world
uint64_t g_fog_after = 0;
bool fog_height_field(const std::string& name) { return name == "height.density" || name == "height.extinction"; }
bool fog_render_field(const std::string& name) {
    return name.starts_with("cameraFade.") || name.starts_with("noise.") || name.ends_with(".noiseBlend");
}
std::optional<float> fog_sample(const std::string& name) {
    float value = 0;
    if (g.world && g_fog_session && g_fog_live && g_fog_live->sample &&
        g_fog_live->sample(name, g.world, g_fog_after, &value) == FogLiveHooks::Sample::Applied) return value;
    return std::nullopt;
}
// A writer's requested value is still useful while pending. Only a matching primary update supplies the
// report's result and winner. A synchronous candidate report may precede publication of the accepted snapshot.
void fog_report(registry::Result& r) {
    if (!g_fog_live) return;
    for (auto it = r.fields.lower_bound({"fog", "game:fog", ""}); it != r.fields.end() && it->first.registry == "fog"; ++it) {
        const auto& [ref, fo] = *it;
        if (std::none_of(fo.chain.begin(), fo.chain.end(), [&](const ChainRow& row) {
                return registry::is_live_registry_row(row) || (fog_render_field(ref.field) && row.kind == registry::WriterKind::Registry);
            })) continue;
        auto& sample = r.fog_samples[ref.field];
        if (!g_transaction_active) sample.value = fog_sample(ref.field);
        sample.winner = fo.winner;
    }
}
void report(bool application = true, uint32_t trigger = kTriggerApply, uint32_t tables = 0, const std::string& late_field = {}) {
    g.report_owed = false;
    g.change_report_immediate = false;
    g.report_owed_at = 0;
    g.tables_changed = false;
    g.tables_changed_at = 0;
    g.tables_changed_count = 0;
    g.bg_report_dirty = false;
    g.bg_report_immediate = false;
    g.bg_report_triggers = kTriggerNone;
    g.bg_report_tables = 0;
    g.late_trigger_field.clear();
    g.runtime_asked = false;  // this report asks kiln.assets' records again when a row needs a name (sfi R3)
    g.runtime = {};
    registry::Result r = g.in->result;
    g.boot_written.clear();
    for (const registry::OldWrite& w : g.in->old)
        if (w.kind == registry::WriterKind::OldPatch) g.boot_written.insert({w.field.registry, w.field.id});
    apply_standin_report(r, *g.in->schema, g.standin_out, g.standin_kept_out, g.standin_partial);
    const EntryRefSet added_entries(r.added.begin(), r.added.end());
    for (const auto& [ref, field] : g.fields) live_row(r, ref, field, added_entries);
    for (const auto& [ref, field] : g.standin_fields)
        if (!g.fields.count(ref)) live_row(r, ref, field, added_entries);  // J3c: a field only a replayed package's stand-in writes
    if (g.world && g.in->record_entry) for (const auto& [entry, body] : g.in->entry_bodies) {
        auto fields = body.value("registryFields", registry::json::object());
        for (auto it = r.fields.lower_bound({entry.registry, entry.id, ""}); it != r.fields.end() && it->first.registry == entry.registry && it->first.id == entry.id; ++it)
            if (!registry::is_raw_field(it->first.field) && fields.contains(it->first.field)) fields[it->first.field] = it->second.result.to_json();
        g.in->record_entry(entry, fields);
    }
    // review-abil: a timing moment whose every event a list edit sets waits (LiveField::waiting): it holds no value in the game
    // (null, as its read), the list edits decide its events, and one line says why; it is no refusal
    for (const auto& [ref, field] : g.fields) {
        if (field.waiting.empty()) continue;
        const auto fo = r.fields.find(ref);
        if (fo == r.fields.end()) continue;
        fo->second.result = Value{}, fo->second.winner = field.waiting_by;
        registry::Line line;
        line.field = ref, line.kind = registry::LineKind::Overridden, line.winner = field.waiting_by, line.loser = field.waiting_of;
        line.text = ref.text() + ": " + field.waiting + "; " + (field.waiting_of.empty() ? std::string("its edit") : field.waiting_of + "'s edit") +
                    " waits and writes nothing until one of the moment's events is free again";
        r.lines.push_back(std::move(line));
    }
    fog_report(r);
    const size_t first = r.refused.size();
    for (const registry::Refusal& x : g.refused) r.refused.push_back(x);
    const size_t live_end = r.refused.size();
    const std::vector<StoreSkipped> skipped = store_skipped();
    for (const auto* fields : {&g.fields, &g.standin_fields})
        for (const auto& [ref, field] : *fields)
            for (const LiveSlot& slot : field.slots) g.slot_places.insert_or_assign(slot.addr, ref.text());
    for (const StoreSkipped& s : skipped) {
        registry::Refusal x;
        x.mod = s.mod, x.source = s.source, x.reason = skipped_text(s);
        r.refused.push_back(std::move(x));
    }
    // this application's refusals, then the skipped writes found since the last report (each once per world)
    size_t logged = 0;
    const size_t from_skipped = live_end + std::min(g.skipped_logged, skipped.size());
    for (size_t i = first; i < r.refused.size() && logged < 50; ++i) {
        if (i >= live_end && i < from_skipped) continue;
        logf(registry::client_only_skip(r.refused[i]) ? KILN_LOG_INFO : KILN_LOG_WARN,
                 "registry (live): %s%s", r.refused[i].mod.empty() ? "" : (r.refused[i].mod + ": ").c_str(), r.refused[i].reason.c_str());
        ++logged;
    }
    const size_t to_log = (live_end - first) + (skipped.size() - std::min(g.skipped_logged, skipped.size()));
    if (to_log > 50) logf(std::all_of(r.refused.begin() + first, r.refused.end(), registry::client_only_skip) ? KILN_LOG_INFO : KILN_LOG_WARN,
                             "registry (live): ... and %zu more (state/registry.json)", to_log - 50);
    g.skipped_logged = skipped.size();
    auto snap = std::make_shared<const registry::Result>(std::move(r));
    log_report_pass(trigger, tables, late_field, snap->fields.size(), false);
    g.reported = snap;
    g.have_report = true;
    g.pending = std::move(snap);  // written by registry_live_publish, outside the store's lock (review finding 10)
    g.pending_set = true;
    g.pending_seq = ++g.report_seq;
    g.pending_application |= application;
    g.runtime = {};
    late_seen();
}

void queue_change_report() {
    if (g.world != 0 && g.in && g.in->post_live_report) {
        g.report_owed = true;
        g.report_owed_at = g_registry_now_ms();
        g.change_report_immediate = true;
        return;
    }
    report(false, kTriggerReportOwed);
    g.pending_change = true;
}

// registry-followups 1: writes made after the last report. registry.json's live rows are rebuilt at each application (world
// load, pack reload, a live change, a drop table bound later), so a write after the last one (another loader's code change
// through kiln.content, as EMF's set_item_max_stack makes; a DLL writing game memory) stayed out of it until the next. The
// tick's publish now looks again: once kiln.content's store generation moved (any Kiln-side write) and kLateWaitMs passed,
// and every kLateScanMs for a write outside Kiln's store. A look compares each bound slot (its bytes and the store's signature
// of it: no copy, nothing written) with what the last report saw, and rebuilds the live rows (report(false): registry.json
// and the Conflicts view, no new generation or ready event) only when one differs. Never per tick: a tick compares the
// generation and the clock. A field that keeps changing doubles the wait, up to kLateWaitMaxMs.
// Review: a look reads at most kLateBatch slots a tick and goes on at the next ticks (under the store's lock, which the game's
// job threads wait for too): reading every slot at once cost about 19 ms at 40,000 bound slots (a pack over every entry's
// stacks or drops binds that many), every 10 s.
constexpr uint64_t kLateWaitMs = 2000, kLateScanMs = 10000, kLateWaitMaxMs = 60000;
constexpr uint64_t kReportOwedMs = 3000;  // a landed turn's report the tick builds when no worker did (registry_live_build_report)
constexpr uint64_t kTableReportDebounceMs = 2500;  // coalesce bursts of late drop-table loads before off-tick report rebuild
constexpr uint64_t kTableReportMaxWaitMs = 10000;  // upper bound on coalescing continuous drop-table loads
constexpr size_t kReportSlice = 256;               // fields/slots per store_mutex slice in build_report_sliced
constexpr size_t kLateBatch = 1024;
void (*g_report_slice_gap)() = nullptr;  // test-only: called between slices of build_report_sliced, outside store_mutex

uint64_t late_signature(uintptr_t addr, uint8_t size) {
    uint8_t b[kSlotBytes] = {};
    const uint8_t ok = rd(addr, b, size) ? 1 : 0;
    const uint64_t store = store_slot_signature(addr);
    uint64_t h = 1469598103934665603ull;
    auto mix = [&h](const void* p, size_t n) {
        for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 1099511628211ull;
    };
    mix(&ok, 1), mix(b, size), mix(&store, sizeof store);
    return h;
}

void late_seen() {  // what the report just built saw (report() calls it last); a look going on starts over at its next turn
    g.late_slots.clear();
    for (const auto& [ref, field] : g.fields)
        for (const LiveSlot& slot : field.slots) g.late_slots.push_back({slot.addr, slot.size, 0});
    // each slot once (formula inputs and list slots are shared by fields), in address order (the store's map is too)
    std::sort(g.late_slots.begin(), g.late_slots.end(), [](const LateSlot& a, const LateSlot& b) { return a.addr != b.addr ? a.addr < b.addr : a.size < b.size; });
    g.late_slots.erase(std::unique(g.late_slots.begin(), g.late_slots.end(), [](const LateSlot& a, const LateSlot& b) { return a.addr == b.addr && a.size == b.size; }),
                       g.late_slots.end());
    for (LateSlot& s : g.late_slots) s.sig = late_signature(s.addr, s.size);
    g.late_next = g.late_slots.size();
    g.late_gen = store_generation();
    g.late_at = g_registry_now_ms();
}

void late_check() {
    if (!g.in || !g.applied || !g.have_report || g.pending_set || g.report_owed || g.bg_report_dirty || g.bg_report_running || g.late_slots.empty()) return;
    if (g.late_next >= g.late_slots.size()) {  // no look going on: one starts when it is due
        const uint64_t now = g_registry_now_ms();
        const bool moved = store_generation() != g.late_gen;
        const uint64_t wait = std::max(g.late_wait, kLateWaitMs);
        if (now < g.late_at || now - g.late_at < (moved ? wait : std::max(wait, kLateScanMs))) return;
        g.late_at = now;
        g.late_gen = store_generation();
        g.late_next = 0;
    }
    const size_t end = std::min(g.late_next + kLateBatch, g.late_slots.size());
    for (; g.late_next < end; ++g.late_next) {
        const LateSlot& s = g.late_slots[g.late_next];
        if (late_signature(s.addr, s.size) == s.sig) continue;
        const auto place_it = g.slot_places.find(s.addr);
        const std::string field = place_it != g.slot_places.end() ? place_it->second : std::string();
        const uint64_t wait = std::max(g.late_wait, kLateWaitMs);
        if (++g.late_rebuilds == 1)
            LOGI("registry (live): a field the registry writes changed after the last report (a later code change or another writer): "
                 "state/registry.json updated (later ones too, at most every %llu s while they keep coming)",
                 static_cast<unsigned long long>(kLateWaitMaxMs / 1000));
        else
            LOGD("registry (live): a later write changed a field the registry writes: state/registry.json updated (%zu)", g.late_rebuilds);
        if (g.in->post_live_report) {
            const uint64_t now = g_registry_now_ms();
            if (!g.bg_report_dirty) g.bg_report_first_at = now;
            g.bg_report_last_at = now;
            g.bg_report_dirty = true;
            g.bg_report_immediate = true;
            g.bg_report_triggers |= kTriggerLateCheck;
            if (!field.empty()) g.late_trigger_field = field;
            g.late_next = g.late_slots.size();
            g.late_wait = std::min(wait * 2, kLateWaitMaxMs);
            return;
        }
        report(false, kTriggerLateCheck, 0, field);  // late_seen: what this report saw, no look going on
        g.late_wait = std::min(wait * 2, kLateWaitMaxMs);
        return;
    }
    if (g.late_next >= g.late_slots.size()) g.late_wait = kLateWaitMs;  // a whole look found nothing changed
}

// Replaying GameStart can select a new fog field after a pack reload or repeat a failed boot write.
// Only the restart rows the boot writer kept can be the base of a live layer.
void discard_unwritten_boot(registry::Result& stage) {
    std::erase_if(stage.fields, [](const auto& kv) {
        const auto& [ref, fo] = kv;
        if (!restart_field(ref, fo) || g.in->boot_fields.contains(ref)) return false;
        if (ref.registry == "fog" || registry::is_raw_field(ref.field)) return true;
        return std::any_of(fo.chain.begin(), fo.chain.end(),
                           [](const ChainRow& c) { return c.kind == registry::WriterKind::Registry; });
    });
}
void snapshot_stage() {
    discard_unwritten_boot(g.in->result);
    g.stage_result = std::make_shared<const registry::Result>(g.in->result);
}

// Each committed transaction is a later composition turn. Preserve claims and chains rather than flattening values.
void rebuild_entry_stage() {
    auto mods = g.in->mods;
    std::vector<registry::Refusal> world_refused;
    for (auto& mod : mods) for (auto& batch : mod.batches) {
        std::erase_if(batch.edits, [&](auto& edit) {
            if (edit.entry == registry::EntryOp::Add) {
                const auto failed = g.entry_failures.find({edit.registry, edit.add_id});
                if (failed == g.entry_failures.end()) return false;
                mod.refused.push_back({mod.id, batch.source, batch.stage, edit.n, failed->second,
                    edit.registry + "|" + edit.add_id, edit.registry, edit.add_id, ""});
                world_refused.push_back(mod.refused.back()); return true;
            }
            if (edit.entry == registry::EntryOp::Remove) for (const auto& [ref, reason] : g.removal_failures) {
                if (ref.registry != edit.registry || !registry::glob_ci(edit.select.id, ref.id)) continue;
                edit.select.except.insert(ref.id);
                mod.refused.push_back({mod.id, batch.source, batch.stage, edit.n, reason, "", ref.registry, ref.id, ""});
                world_refused.push_back(mod.refused.back());
            }
            return false;
        });
    }
    auto result = registry::compose(*g.in->schema, g.in->base, g.in->old, mods);
    result.refused.insert(result.refused.end(), world_refused.begin(), world_refused.end());
    result.refused.insert(result.refused.begin(), g.in->pre_refused.begin(), g.in->pre_refused.end());
    discard_unwritten_boot(result);
    for (const auto& [ref, field] : g.in->boot_fields) result.fields[ref] = field;
    g.stage_result = std::make_shared<const registry::Result>(std::move(result));
    g.in->adopt_recompose = true;
    g.prepared.reset();  // built again at its first need (prepared_base)
    ++g.epoch;
}

// The base's composition index for live changes (compose_after's PreparedBase), built at its first need, under store_mutex
// (dev.32 round 3, start speed: the handoff no longer builds a second index of the base at every start, 170-440 ms on a lab
// server; a start whose mods make no live change never builds it).
std::atomic<uint64_t> g_prepared_builds{0};
const registry::PreparedBase& prepared_base() {
    if (!g.prepared) g.prepared = registry::prepare_base(g.in->base, g.stage_result.get()), ++g_prepared_builds;
    return *g.prepared;
}

void compose_changes() {
    ++g.epoch;  // what a pass reads may differ now (a prepared turn's reads are stale)
    registry::Result result = *g.stage_result;
    std::vector<const LiveState::Change*> ordered;
    for (const auto& [h, change] : g.changes)
        if (change.order && !retired(change.owner) && !inactive_now(change)) ordered.push_back(&change);
    std::sort(ordered.begin(), ordered.end(), [](const auto* a, const auto* b) { return a->order < b->order; });
    for (const auto* change : ordered) {
        registry::ModInput input;
        input.id = change->mod; input.batches = change->batches; input.refused = change->refused;
        input.generation = generation_of(change->mod);
        if (!change->world_except.empty() && change->except_world == g.world)
            for (auto& batch : input.batches)
                for (auto& edit : batch.edits)
                    if (const auto it = change->world_except.find({batch.source, edit.n}); it != change->world_except.end())
                        edit.select.except.insert(it->second.begin(), it->second.end());
        result = registry::compose_after(*g.in->schema, g.in->base, prepared_base(), result, {input});
        result.refused.insert(result.refused.end(), change->refused.begin(), change->refused.end());
    }
    g.in->result = std::move(result);
}

// Lore note texts changed while the game runs (registry "lore", SetTexts): the committed changes' rows, in commit order, are the
// text lookup's live layer (newcontent.cpp, over this start's texts and the server's). A later change's language replaces an
// earlier one's. A change reverted, gone with its owner or left out of this world is not in the list, so the note shows the
// start's text or the game's own again. Caller holds store_mutex().
void sync_live_lore_texts() {
    if (!nc_live_lore_texts_hook || !g.in) return;
    std::vector<const LiveState::Change*> active;
    for (const auto& [h, change] : g.changes)
        if (change.order && !retired(change.owner) && !inactive_now(change)) active.push_back(&change);
    std::sort(active.begin(), active.end(), [](const auto* a, const auto* b) { return a->order < b->order; });
    std::vector<GameTextRow> rows;
    for (const auto* change : active)
        for (const auto& batch : change->batches)
            for (const auto& edit : batch.edits) {
                if (!edit.game_texts || edit.registry != "lore") continue;
                std::string id = lower(edit.select.id);
                if (id.find(':') == std::string::npos) id = "game:" + id;
                const auto shown = g.in->result.game_texts.find({"lore", id});
                // refused by the composition (no such note): nothing of it shows
                if (shown == g.in->result.game_texts.end() ||
                    std::find(shown->second.mods.begin(), shown->second.mods.end(), change->mod) == shown->second.mods.end())
                    continue;
                // a server-side mod's texts go to the joining players, as this start's do (stage.cpp's game_text_rows)
                const bool send = g.in->server_mods.count(change->mod) != 0;
                for (const auto& [slot, texts] : edit.texts)
                    rows.push_back({"lore", id, 0, slot, texts, change->mod, {}, change->owner, send});
            }
    nc_live_lore_texts_hook(rows);
}

bool has_lore_texts(const std::vector<registry::Batch>& batches) {
    for (const auto& batch : batches)
        for (const auto& edit : batch.edits)
            if (edit.game_texts && edit.registry == "lore") return true;
    return false;
}

bool refuse_removals(const std::map<registry::EntryRef, std::string>& failures) {
    bool changed = false;
    for (const auto& [ref, why] : failures) changed |= g.removal_failures.emplace(ref, why).second;
    if (changed) { rebuild_entry_stage(); compose_changes(); }
    return changed;
}
std::map<registry::EntryRef, std::string> failed_drop_exclusions(bool written) {
    std::map<registry::EntryRef, std::string> failed;
    for (auto it = g.in->result.fields.lower_bound({"drops", "", ""});
         it != g.in->result.fields.end() && it->first.registry == "drops"; ++it) {
        const auto& [ref, outcome] = *it;
        if (ref.field != "entries") continue;
        // Fast-path: check whether this drop table has any item-removal check row before touching pending_tables or decoding slots.
        const bool has_removal = std::any_of(outcome.chain.begin(), outcome.chain.end(), [](const ChainRow& row) {
            return row.kind == registry::WriterKind::Check && row.source.starts_with("removal:") && row.element.on;
        });
        if (!has_removal) continue;
        if (g.pending_tables.contains(ref)) continue;
        const auto field = g.fields.find(ref);
        bool bound = field != g.fields.end();
        std::optional<Value> actual;
        if (written && bound) {
            std::vector<SlotBytes> bytes(field->second.slots.size());
            for (size_t i = 0; i < bytes.size(); ++i) {
                const auto slot = field->second.slots[i]; Slot state;
                if (!rd(slot.addr, bytes[i].data(), slot.size) || (store_slot_copy(slot.addr, &state) && state.foreign)) { bound = false; break; }
            }
            if (bound) actual = field->second.decode(bytes, nullptr);
        }
        for (const auto& row : outcome.chain) {
            if (row.kind != registry::WriterKind::Check || !row.source.starts_with("removal:") || !row.element.on) continue;
            const Value* value = actual && actual->kind == Value::List && row.element.index < actual->list.size()
                ? actual->list[row.element.index].leaf(row.element.leaf) : nullptr;
            if (!bound || (written && (!value || value->as_double() != 0))) {
                const registry::EntryRef item{"items", row.source.substr(8)};
                failed[item] = "drop exclusion for " + item.id + " could not be " + (written ? "written safely" : "bound") + "; item removal was not applied";
            }
        }
    }
    return failed;
}
void reconcile_registered_entries() {
    if (!g.in->entry_registered || !g.world) return;
    bool changed = false;
    for (const auto& [ref, definition] : g.entry_catalog) {
        // G13 (review-gate-g13 R9): a declared registry's added entry is Kiln's, never the content store's to register
        if (g.entry_failures.count(ref) || registry::declared::is_declared_name(ref.registry)) continue;
        std::string why;
        if (!g.in->entry_registered(ref, &why)) {
            g.entry_failures[ref] = "entry " + ref.registry + "[" + ref.id + "] did not register in this world: " + why;
            changed = true;
        }
    }
    if (changed) rebuild_entry_stage();
}

bool pump_retiring() {
    std::set<KilnOwner> owners;
    { std::lock_guard lock(g_retiring_mu); owners.swap(g_retiring); }
    bool changed = false;
    for (KilnOwner owner : owners) {
        g.dead.insert(owner);
        for (auto it = g.changes.begin(); it != g.changes.end();) {
            if (it->second.owner != owner) { ++it; continue; }
            changed |= it->second.order != 0;
            it = g.changes.erase(it);
        }
    }
    return changed;
}

std::vector<uintptr_t> change_slots(uint64_t handle);
uint32_t foreign_slots(const std::vector<uintptr_t>& slots);

std::string binding_refusal(uint64_t handle) {
    const std::string prefix = "live:" + std::to_string(handle) + ":";
    const auto refusal = std::find_if(g.refused.begin(), g.refused.end(), [&](const auto& row) { return row.source.rfind(prefix, 0) == 0; });
    return refusal == g.refused.end() ? std::string() : refusal->reason;
}
// fog_check binds game:fog before any write. fog_written publishes the composition after the flush.
bool fog_live_rows(const registry::Result& r, std::string_view prefix = {}) {
    if (!g_fog_live) return false;
    for (auto it = r.fields.lower_bound({"fog", "game:fog", ""}); it != r.fields.end() && it->first.registry == "fog"; ++it)
        for (const auto& row : it->second.chain)
            if ((registry::is_live_registry_row(row) || (prefix.empty() && fog_render_field(it->first.field) &&
                 row.kind == registry::WriterKind::Registry)) && row.source.starts_with(prefix)) return true;
    return false;
}
const ChainRow* unsupported_height_step(const std::string& name, const registry::FieldOutcome& field) {
    if (fog_height_field(name) || fog_render_field(name)) for (const auto& row : field.chain)
        if (registry::is_live_registry_row(row) && row.op.base_game) return &row;
    return nullptr;
}
FogFields fog_fields(bool unsupported_only = false) {
    FogFields out;
    const auto& fields = g.in->result.fields;
    for (auto it = fields.lower_bound({"fog", "game:fog", ""}); it != fields.end() && it->first.registry == "fog"; ++it) {
        const auto& [ref, fo] = *it;
        if (!registry::is_raw_field(ref.field) && (!unsupported_only || unsupported_height_step(ref.field, fo))) out[ref.field] = &fo;
    }
    return out;
}
void fog_refuse(const std::map<std::string, std::string>& refused, const FogFields& fields) {
    std::map<std::string_view, std::map<std::string_view, const ChainRow*>> unsupported;
    for (const auto& [name, why] : refused) {
        const auto fo = fields.find(name);
        if (fo == fields.end()) continue;
        const auto& chain = fo->second->chain;
        // Keep the first rejected step on each field per batch. A field-wide failure still
        // belongs to the latest submission, even when it runs below an already accepted stack layer.
        if (unsupported_height_step(name, *fo->second)) {
            for (const auto& row : chain) if (registry::is_live_registry_row(row) && row.op.base_game)
                unsupported[row.source].try_emplace(name, &row);
            continue;
        }
        const ChainRow* last = nullptr;
        uint64_t order = 0;
        for (const auto& [handle, change] : g.changes) {
            if (change.order <= order) continue;
            const auto prefix = "live:" + std::to_string(handle) + ":";
            auto row = std::find_if(chain.rbegin(), chain.rend(), [&](const ChainRow& c) {
                return registry::is_live_registry_row(c) && c.source.starts_with(prefix);
            });
            if (row != chain.rend()) last = &*row, order = change.order;
        }
        if (last) refuse_rows({"fog", "game:fog", name}, last->mod, last->source, last->stage, last->n, "live fog: " + why);
    }
    if (unsupported.empty()) return;
    // Selectors see edits in submission order, even when the generation bands reverse two
    // writers in a field's chain. Retry later batches and dependent selectors after recomposing.
    const registry::Batch* first = nullptr;
    uint64_t order = 0;
    for (const auto& [handle, change] : g.changes) {
        if (!change.order) continue;
        for (const auto& batch : change.batches) {
            if (first && std::tie(change.order, batch.stage) >= std::tie(order, first->stage)) continue;
            if (unsupported.contains(batch.source)) first = &batch, order = change.order;
        }
    }
    if (!first) return;
    const auto& steps = unsupported.at(first->source);
    bool earlier = false;
    for (const auto& edit : first->edits) {
        const auto step = steps.find(edit.field);
        if (step == steps.end() || step->second->n != edit.n) continue;
        if (earlier && !edit.select.where.empty()) continue;
        const ChainRow& row = *step->second;
        refuse_rows({"fog", "game:fog", edit.field}, row.mod, row.source, row.stage, row.n, "live fog: " + refused.at(edit.field));
        earlier = true;
    }
}
void fog_check(const FogFields& fields) {
    if (fields.empty()) return;
    std::map<std::string, std::string> refused;
    g_fog_live->check(fields, &refused);
    fog_refuse(refused, fields);
}
void fog_gate_pump();
void fog_gate_reset();
bool fog_gate_layer(uint64_t handle);
bool g_fog_refresh = false;
void fog_expire_world(bool host_continues) {
    if (!g.in || !g.world || !g_fog_live) return;
    // Expire a submitted manual draft as a whole. For committed mixed changes,
    // only this client's rows go away. The server and process edits remain.
    bool changed = false;
    for (auto it = g.changes.begin(); it != g.changes.end();) {
        auto& change = it->second;
        if (!change.world) { ++it; continue; }
        if (!change.order) change.fog_expired = true;
        bool any = false, removed = false;
        for (auto& batch : change.batches) {
            removed |= std::erase_if(batch.edits, [](const auto& edit) { return edit.registry == "fog"; }) != 0;
            any |= !batch.edits.empty();
        }
        changed |= removed;
        if (removed && (!any || (!change.order && !per_entry(change)))) {
            // RegistryDispatch still holds this WorldLoad handle for Reauthor until the host world changes.
            // Keep only an inactive replacement target, with the same ownership, order and world checks.
            if (!host_continues || !change.order || change.point != KILN_REGISTRY_LIVE_WORLD_LOAD) {
                it = g.changes.erase(it);
                continue;
            }
            change.batches.clear(), change.bytes = 0, change.refused.clear();
            change.world_rows.clear(), change.world_except.clear();
            change.fog_expired = change.inactive = true, change.inactive_world = g.world;
        }
        ++it;
    }
    if (changed) {
        compose_changes();
        // On a host only the registry thread may read the store's game slots for a report.
        g.report_owed = true, g.report_owed_at = g_registry_now_ms(), g.change_report_immediate = true;
    } else ++g.epoch;  // invalidate preparations made for this client even before its first fog change landed
}
void fog_disarm() {
    fog_gate_reset();
    g_fog_refresh = false;
    if (!g.in || !g_fog_live) return;
    std::map<std::string, std::string> ignored;
    g_fog_live->publish({}, 0, &ignored);
}
void fog_written() {
    if (!g_fog_live || !g.in || !g_fog_session) return;
    g_fog_refresh = false;
    const FogFields fields = fog_fields();
    std::map<std::string, std::string> refused;
    g_fog_live->publish(fields, g.world, &refused);  // an unchanged composition publishes nothing
    if (!fields.empty() && g_fog_live->updates) g_fog_after = g_fog_live->updates();
    fog_refuse(refused, fields);
}
// Only the submitting change's own render rows make its reply PendingResource.
bool fog_pending(const std::string& prefix) { return g.in && fog_live_rows(g.in->result, prefix); }
constexpr const char* kFogPending = "game:fog's values reach the renderer at its next fog update (live fog)";
void prepare_bindings() {
    g.refused.clear(); g.refused_keys.clear();
    put_all();
    // Evaluation can fail over this world's values even when the copied archive values admitted the edit.
    // Fold every bound slot before any write, including dependent slots read by formulas and lists.
    std::set<uintptr_t> seen;
    for (const auto& [ref, field] : g.fields)
        for (const auto& slot : field.slots)
            if (seen.insert(slot.addr).second) {
                uint8_t bytes[kSlotBytes] = {};
                store_effective(slot.addr, slot.size, bytes);
            }
}
// The Kiln places of the bound fields on these slots ("items[game:x].maxStack"), for reasons that never carry a process
// address (review4 nit): at most three, then a count.
std::string places_of(const std::set<uintptr_t>& slots) {
    std::string out;
    size_t named = 0, more = 0;
    for (const auto& [ref, field] : g.fields) {
        if (std::none_of(field.slots.begin(), field.slots.end(), [&](const LiveSlot& s) { return slots.count(s.addr) != 0; })) continue;
        if (named == 3) { ++more; continue; }
        out += (named++ ? ", " : "") + ref.text();
    }
    if (!named) return "a game memory slot";
    return more ? out + " and " + std::to_string(more) + " more" : out;
}
std::string write_failure(const std::set<uintptr_t>& slots) { return "the game memory write of " + places_of(slots) + " failed"; }
std::set<uintptr_t> slots_in(const std::vector<uintptr_t>& slots, const std::set<uintptr_t>& of) {
    std::set<uintptr_t> out;
    for (uintptr_t a : slots) if (of.count(a)) out.insert(a);
    return out;
}
// A retained change that cannot apply whole in this world is deactivated for this world only (review4 NS2): its handle
// stays valid (revert works), a process change is tried again in the next world, and its owner's mod is named in the report.
void reject_change(uint64_t handle, LiveState::Change& change, const std::string& why, std::vector<registry::Refusal>* rejected) {
    change.inactive = true, change.inactive_world = g.world;
    const std::string after = change.world ? "the change stays inactive for the rest of this world"
                                           : "the change is kept and tried again when the next world loads";
    const std::string reason = not_exact_reason(why)
        ? why + "; live change " + std::to_string(handle) + " not applied in this world; " + after
        : "live change " + std::to_string(handle) + " not applied in this world: " + why + "; " + after;
    rejected->push_back({change.mod, "live:" + std::to_string(handle) + ":", registry::Stage::Alter, 0, reason, ""});
}
// Binding and evaluation failures only. A slot another writer took after Kiln's layer stays with that writer for the world
// (ruling 2026-11-22 5:22 PM): the store leaves that one slot out and reports it, the change's other fields stay.
bool reject_unbound_changes(const std::set<uint64_t>& candidates, std::vector<registry::Refusal>* rejected) {
    bool any = false;
    for (auto& [handle, change] : g.changes) {
        if (!change.order || candidates.count(handle) || inactive_now(change)) continue; // the committing caller rolls its own candidates back
        const std::string why = binding_refusal(handle);
        if (why.empty()) continue;
        reject_change(handle, change, why, rejected);
        any = true;
    }
    return any;
}
// A failed write is charged per slot (review4 NM1): a retained change is rejected only when one of its own slots did not land,
// never for another change's slot, an unrelated pack edit's slot or the committing candidate's own failure.
bool reject_unwritten_changes(const std::set<uint64_t>& candidates, const std::set<uintptr_t>& unwritten, std::vector<registry::Refusal>* rejected) {
    bool any = false;
    for (auto& [handle, change] : g.changes) {
        if (!change.order || candidates.count(handle) || inactive_now(change)) continue;
        const std::set<uintptr_t> mine = slots_in(change_slots(handle), unwritten);
        if (mine.empty()) continue;
        reject_change(handle, change, write_failure(mine), rejected);
        any = true;
    }
    return any;
}
// review4 NS6: an entry-point change whose binding or evaluation refused some entries (an inexact whole-number cost, an entry
// missing in this world, a config the entry lacks) leaves those entries out for this world and applies the rest. True: an
// entry was newly left out (the caller recomposes and binds again). A row without an entry falls back to the whole change.
bool exclude_refused_entries(const std::vector<registry::Refusal>& refused) {
    bool any = false;
    for (auto& [handle, change] : g.changes) {
        if (!change.order || inactive_now(change) || !per_entry(change)) continue;
        const std::string prefix = "live:" + std::to_string(handle) + ":";
        std::vector<const registry::Refusal*> rows;
        for (const auto& r : refused)
            if (r.source.rfind(prefix, 0) == 0) rows.push_back(&r);
        if (rows.empty() || std::any_of(rows.begin(), rows.end(), [](const auto* r) { return r->id.empty(); })) continue;
        if (change.except_world != g.world) change.world_except.clear(), change.world_rows.clear(), change.except_world = g.world;
        auto exclude = [&](const registry::Refusal& r) {
            if (change.world_except[{r.source, r.n}].insert(r.id).second) {
                change.world_rows.push_back(r);
                any = true;
            }
        };
        for (const auto* r : rows) {
            exclude(*r);
            if (r->registry != "fog" || (!fog_height_field(r->field) && !fog_render_field(r->field))) continue;
            const auto field = g.in->result.fields.find({"fog", "game:fog", r->field});
            if (field == g.in->result.fields.end()) continue;
            if (std::none_of(field->second.chain.begin(), field->second.chain.end(), [&](const ChainRow& step) {
                return registry::is_live_registry_row(step) && step.op.base_game && step.source == r->source && step.n == r->n;
            })) continue;
            // The renderer rejects game-base steps independently of their input. Exclude the
            // other selected steps of that kind from this batch in the same pass, with a row
            // for each. Recompose before judging other authors' claims or dependent selectors.
            std::set<uint32_t> conditional;
            for (const auto& batch : change.batches) if (batch.source == r->source)
                for (const auto& edit : batch.edits) if (!edit.select.where.empty()) conditional.insert(edit.n);
            auto sibling = *r;
            for (const auto& step : field->second.chain) {
                if (!registry::is_live_registry_row(step) || !step.op.base_game || step.source != r->source ||
                    step.n == r->n || conditional.contains(step.n)) continue;
                sibling.n = step.n;
                exclude(sibling);
            }
        }
    }
    return any;
}
// A refusal row once: a pass that keeps the rows of an earlier pass binds again and would repeat the stage's own rows.
void keep_row(const registry::Refusal& r) {
    const bool seen = std::any_of(g.refused.begin(), g.refused.end(), [&](const registry::Refusal& x) {
        return x.mod == r.mod && x.source == r.source && x.n == r.n && x.reason == r.reason;
    });
    if (!seen) g.refused.push_back(r);
}
struct ApplyOutcome {
    std::string error;      // a write that did not land after every charge and retry (address-free); empty: all verified
    std::string candidate;  // the committing candidate's own write failure; empty: none
    std::string unbound;    // the candidate's binding or evaluation refusal (a MANUAL transaction refuses whole)
    uint64_t failed = 0;    // the candidate whose write or binding failed (a turn of several, registry_live_replace)
    std::map<uint64_t, std::vector<registry::Refusal>> entries;  // each candidate's entries refused alone in this world (review4 NS6)
};
// Bind, flush and charge failures. charge=false (a rollback, a revert, an owner's cleanup): a failed write is reported to the
// caller as unverified and charged to no retained change. keep_refused: the rows found before this pass stay (a commit's
// rollback keeps the rows of the changes its first pass rejected, review4 NM1).
// extra: rows of this turn that no composition carries (its candidates refused whole before it composed), kept like prior's.
ApplyOutcome apply_changes(const std::set<uint64_t>& candidates, bool keep_refused = false, bool application = false, bool charge = true,
                           const std::vector<registry::Refusal>* extra = nullptr, bool as_change = true) {
    std::vector<registry::Refusal> prior;
    if (keep_refused) prior = std::move(g.refused); // changed pack sections can add their own restart diagnostics
    std::vector<registry::Refusal> rejected;
    ApplyOutcome out;
    std::set<uintptr_t> unwritten;  // the last flush's
    reconcile_registered_entries();
    // A committing candidate has already composed/pruned its copied IR. Only recompose again if
    // preflight removes another retained change; ordinary applications/reverts start from scratch.
    if (candidates.empty()) compose_changes();
    for (;;) {
        if (g.world && g.in->prepare_visibility) {
            const auto failed = g.in->prepare_visibility(g.in->result, g.in->nums);
            if (refuse_removals(failed)) continue;
        }
        StoreFoldCacheScope fold_cache;
        prepare_bindings();
        if (g_fog_live) fog_check(fog_fields());  // validate the renderer's snapshot before any write
        if (refuse_removals(failed_drop_exclusions(false))) continue;
        if (exclude_refused_entries(g.refused)) { compose_changes(); continue; }
        if (reject_unbound_changes(candidates, &rejected)) { compose_changes(); continue; }
        // fail before writing any part of a candidate
        for (uint64_t candidate : candidates)
            if (const std::string why = binding_refusal(candidate); !why.empty() && out.unbound.empty()) out.unbound = why, out.failed = candidate;
        if (!out.unbound.empty()) break;
        std::vector<uintptr_t> missed;
        std::string ignored;  // store_flush's text names a process address; reasons name Kiln places instead
        store_flush_checked(&ignored, &missed);
        gd_section_written();  // kiln.gamedata's slots: events re-sorted, the buff mirror follows (dev.32 buffs, abilities)
        tool_wear_written();   // G11b: items.toolWear's cells to kiln.items
        action_speed_written();  // attr-gear: items.attackSpeed's cells to kiln.combat
        visibility_range_written();  // dev.33.37: creatures.visibilityRange's cells to kiln.world.relevance
        catch_count_written();       // 1.0: fishing.catchCountFactor's cells to kiln.fishing
        mod_bonus_written();     // lane modattr-equip: mod attribute bonuses on items to kiln.combat
        base_stock_written();  // cstock-live step 2: storage.craftingStock's cells to kiln-items' crafting stock overlay
        unwritten = {missed.begin(), missed.end()};
        if (refuse_removals(failed_drop_exclusions(true))) continue;
        const std::string visibility_error = g.in->verify_visibility ? g.in->verify_visibility(missed) : std::string();
        if (!visibility_error.empty()) {
            std::map<registry::EntryRef, std::string> failed;
            for (const auto& ref : g.in->result.removed)
                if (ref.registry == "items" || ref.registry == "recipes") failed[ref] = visibility_error;
            if (refuse_removals(failed)) continue; // remove every related hide and restore successful half-writes first
            out.error = visibility_error;
            break;
        }
        if (unwritten.empty()) { if (g.world && g.in->publish_visibility) g.in->publish_visibility(); break; }
        for (uint64_t candidate : candidates) {
            const std::set<uintptr_t> mine = slots_in(change_slots(candidate), unwritten);
            if (!mine.empty()) { out.candidate = write_failure(mine), out.failed = candidate; break; } // the caller rolls the candidates back
        }
        if (!out.candidate.empty()) break;
        // A retained change whose own slot failed is removed whole and the remaining layers are flushed again, so no
        // successful half-change is left waiting for the next world.
        if (!charge || !reject_unwritten_changes(candidates, unwritten, &rejected)) break;
        compose_changes();
    }
    // A candidate can still roll back (including after a successful flush). Its turn publishes only on acceptance.
    if (candidates.empty()) fog_written();
    if (!unwritten.empty() && out.candidate.empty()) {
        out.error = write_failure(unwritten);
        for (auto& refusal : rejected) refusal.reason += "; rollback unverified: " + out.error;
        if (charge) // a slot of no live change (a pack's or the stage's edit): named for the edit that owns it
            for (const auto& [ref, field] : g.fields)
                if (std::any_of(field.slots.begin(), field.slots.end(), [&](const LiveSlot& s) { return unwritten.count(s.addr) != 0; }))
                    if (auto fo = g.in->result.fields.find(ref); fo != g.in->result.fields.end())
                        refuse(ref, registry_rows(fo->second), "the game memory write failed; this edit was not applied");
    }
    sync_live_lore_texts();
    for (const auto& r : prior) keep_row(r);
    if (extra) for (const auto& r : *extra) keep_row(r);
    for (const auto& r : rejected) keep_row(r);
    for (const auto& [handle, change] : g.changes)  // entries left out for this world keep their rows in every report of it
        if (change.order && change.except_world == g.world && !inactive_now(change))
            for (const auto& r : change.world_rows) {
                keep_row(r);
                if (candidates.count(handle)) out.entries[handle].push_back(r);
            }
    if (application) report(true, kTriggerApply);
    else if (as_change) queue_change_report();
    else if (g.world != 0 && g.in && g.in->post_live_report) {
        const uint32_t tbls = std::exchange(g.tables_changed_count, 0);
        g.tables_changed = false;
        g.tables_changed_at = 0;
        if (!g.report_owed) {
            const uint64_t now = g_registry_now_ms();
            if (!g.bg_report_dirty) g.bg_report_first_at = now;
            g.bg_report_last_at = now;
            g.bg_report_dirty = true;
            g.bg_report_immediate = true;
            g.bg_report_triggers |= kTriggerApply;
            if (tbls > 0) {
                g.bg_report_triggers |= kTriggerTablesChanged;
                g.bg_report_tables += tbls;
            }
        }
    } else {
        uint32_t trig = kTriggerApply;
        const uint32_t tbls = std::exchange(g.tables_changed_count, 0);
        if (tbls > 0) trig |= kTriggerTablesChanged;
        report(false, trig, tbls);
    }
    return out;
}

ApplyOutcome apply_changes(uint64_t candidate = 0, bool keep_refused = false, bool application = false, bool charge = true) {
    return apply_changes(candidate ? std::set<uint64_t>{candidate} : std::set<uint64_t>{}, keep_refused, application, charge);
}

KilnResult change_of(KilnOwner owner, uint64_t handle, LiveState::Change** out) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    if (retired(owner)) return KILN_ERR_REVOKED;
    const auto it = g.changes.find(handle);
    if (it == g.changes.end()) return KILN_ERR_NOT_FOUND;
    if (it->second.owner != owner) return KILN_ERR_INVALID_ARGUMENT;
    *out = &it->second;
    return KILN_OK;
}

std::string edit_key(const registry::Edit& e) {
    if (e.entry != registry::EntryOp::None)  // by entry: a new entry op is new even when the mod had another one at the start
        return e.registry + "#entry:" + (e.entry == registry::EntryOp::Add ? "add:" + lower(e.add_id) : "remove:" + lower(e.select.id));
    if (!e.raw.empty()) return e.registry + "#raw";
    return e.registry + "." + (e.element.on ? e.element.list : registry::generic_path(e.field));
}

bool same_entry_intent(const registry::Edit& a, const registry::Edit& b) {
    return a.entry == b.entry && a.registry == b.registry && a.add_id == b.add_id && a.like == b.like &&
        a.add_fields == b.add_fields && a.select.id == b.select.id && a.select.where == b.select.where &&
        a.select.has == b.select.has && a.select.has_not == b.select.has_not && a.exclusive == b.exclusive && a.yield == b.yield;
}

// The data batches (source "content/...") of the kept inputs replaced by the sections now; an edit naming what the start
// never decoded, or an entry add / remove the start did not have, refused ("needs a restart").
void recompose(const std::vector<RegistrySection>& sections) {
    std::vector<registry::ModInput> mods = g.in->mods;
    auto is_data = [](const std::string& source) { return source.rfind("content/", 0) == 0; };
    std::vector<registry::Refusal> again;  // the changed sections' own refusals and the mapping check's: in registry.json as at the start
    // a section is changed when its file is new or its text is not the last application's; the stage's refusals of a changed
    // or removed file are replaced by what reading it again says, the others stay as the stage made them
    std::set<std::string> stale;  // "<mod>|<source>" and "<mod>|<rel>" of changed and removed files
    std::set<std::string> now_rels;
    for (const RegistrySection& s : sections) {
        now_rels.insert(s.rel);
        const auto h = g.hashes.find(s.rel);
        if (h == g.hashes.end() || h->second != s.hash) stale.insert(s.mod + "|" + s.source), stale.insert(s.mod + "|" + s.rel);
    }
    for (const auto& [rel, info] : g.section_of)
        if (!now_rels.count(rel)) stale.insert(info.first + "|" + info.second), stale.insert(info.first + "|" + rel);
    for (registry::ModInput& m : mods) {
        std::set<std::string> before;
        std::vector<registry::Batch> frozen;
        for (const registry::Batch& bt : m.batches) if (is_data(bt.source)) {
            auto entries = bt; entries.edits.clear();
            for (const registry::Edit& e : bt.edits) {
                before.insert(edit_key(e));
                if (e.entry != registry::EntryOp::None) entries.edits.push_back(e);
            }
            if (!entries.edits.empty()) frozen.push_back(std::move(entries));
        }
        auto entry_restart = [&](const registry::Batch& batch, const registry::Edit& edit) {
            registry::Refusal r{m.id, batch.source, batch.stage, edit.n,
                "RestartRequired: " + edit.registry + " entry intent changed after GameStart; the original entry operation is kept until restart", "",
                edit.registry, edit.entry == registry::EntryOp::Add ? edit.add_id : edit.select.id, ""};
            again.push_back(std::move(r));
        };
        std::set<const registry::Edit*> matched;
        std::erase_if(m.batches, [&](const registry::Batch& bt) { return is_data(bt.source); });
        std::erase_if(m.refused, [&](const registry::Refusal& r) { return is_data(r.source); });
        std::vector<registry::Batch> data;
        for (const RegistrySection& s : sections) {
            if (s.mod != m.id) continue;
            const bool changed = stale.count(s.mod + "|" + s.source) != 0;
            for (registry::Batch bt : s.batches) {
                std::erase_if(bt.edits, [&](const registry::Edit& edit) {
                    if (edit.entry == registry::EntryOp::None) return false;
                    for (const auto& batch : frozen) if (batch.source == bt.source && batch.stage == bt.stage)
                        for (const auto& old : batch.edits) if (!matched.count(&old) && same_entry_intent(old, edit)) {
                            matched.insert(&old); return true;
                        }
                    entry_restart(bt, edit);
                    return true; // only the frozen GameStart intent is ever replayed
                });
                if (g.in->check) {  // every batch: an unchanged section's refused edits were taken out at the start too
                    std::vector<registry::Refusal> r;
                    g.in->check(&bt, &r);
                    for (const registry::Refusal& x : r) {
                        m.refused.push_back(x);
                        if (changed) again.push_back(x);
                    }
                }
                std::erase_if(bt.edits, [&](const registry::Edit& e) {
                    if (!e.raw.empty()) {
                        const registry::RawWrite* missing = nullptr;
                        for (const auto& rw : e.raw)
                            if (!g.start_raw.count(e.registry + "#raw:" + rw.key)) { missing = &rw; break; }
                        if (!missing) return false;
                        registry::Refusal r;
                        r.mod = m.id, r.source = bt.source, r.stage = bt.stage, r.n = e.n;
                        r.registry = e.registry, r.id = e.select.id, r.field = missing->path, r.raw = true;
                        r.reason = "RestartRequired: " + e.registry + ": raw path \"" + missing->path +
                                   "\": the base was read at start; this edit was not applied";
                        g.refused.push_back(std::move(r));
                        return true;
                    }
                    const std::string k = edit_key(e);
                    if (before.count(k) || (k.find('#') == std::string::npos && g.in->decoded.count(k))) return false;
                    // the stable token first (registry.json, the reload reply, kilnctl status, the launcher)
                    registry::Refusal r;
                    r.mod = m.id, r.source = bt.source, r.stage = bt.stage, r.n = e.n;
                    r.registry = e.registry, r.id = e.select.id;
                    r.field = e.element.on ? e.element.list : registry::generic_path(e.field);
                    r.reason = "RestartRequired: " + k + ": the base was read at start; this edit was not applied";
                    g.refused.push_back(r);
                    return true;
                });
                data.push_back(std::move(bt));
            }
            for (const registry::Refusal& r : s.refused) {
                m.refused.push_back(r);
                if (changed) again.push_back(r);
            }
            if (changed && !s.error.empty())
                again.push_back({s.mod, s.rel, registry::Stage::Alter, 0, s.rel + ": " + s.error + "; nothing of this file's registry section was applied", ""});
        }
        for (const auto& batch : frozen) for (const auto& edit : batch.edits)
            if (!matched.count(&edit)) entry_restart(batch, edit); // removed/changed operation or deleted file
        data.insert(data.begin(), frozen.begin(), frozen.end());
        // Match Runner::run: data precedes queued code and recorded callback turns, on every recompose too.
        m.batches.insert(m.batches.begin(), std::make_move_iterator(data.begin()), std::make_move_iterator(data.end()));
    }
    for (const RegistrySection& s : sections)  // a mod that had no registry content at the start
        if (std::none_of(mods.begin(), mods.end(), [&](const registry::ModInput& m) { return m.id == s.mod; })) {
            registry::Refusal r;
            r.mod = s.mod, r.source = s.source;
            r.reason = "RestartRequired: a registry section added after the start needs a restart; this edit was not applied";
            g.refused.push_back(r);
        }
    registry::Result next = registry::compose(*g.in->schema, g.in->base, g.in->old, mods, g.in->result);
    // Compare fog against the boot writer, even under live layers. Name the changed section so its next reload replaces the refusal.
    auto restart_writer = [&](const registry::FieldOutcome* fo) -> const registry::ChainRow* {
        if (!fo) return nullptr;
        for (auto row = fo->chain.rbegin(); row != fo->chain.rend(); ++row)
            if (row->kind == registry::WriterKind::Registry && stale.count(row->mod + "|" + row->source)) return &*row;
        return nullptr;
    };
    std::set<registry::FieldRef> restart_refs;
    for (const auto* fields : {&next.fields, &g.in->result.fields})
        for (const auto& [fr, fo] : *fields)
            if (restart_field(fr, fo)) restart_refs.insert(fr);
    for (const registry::FieldRef& fr : restart_refs) {
        const auto now = next.fields.find(fr);
        const auto& prior = fr.registry == "fog" ? g.in->boot_fields : g.in->result.fields;
        const auto old = prior.find(fr);
        const registry::FieldOutcome* now_fo = now == next.fields.end() ? nullptr : &now->second;
        const registry::FieldOutcome* old_fo = old == prior.end() ? nullptr : &old->second;
        if (now_fo && old_fo && now_fo->result == old_fo->result) continue;
        if (!now_fo && !old_fo) continue;
        LOGI("registry: %s changes at the next start (a restart field)", fr.text().c_str());
        const registry::ChainRow* by = restart_writer(now_fo);
        if (!by) by = restart_writer(old_fo);  // the reloaded section no longer edits it: named for the edit it had
        if (!by) continue;                     // not a reloaded section's (an old path's); kiln.log has it
        registry::Refusal r;
        r.mod = by->mod, r.source = by->source, r.stage = by->stage, r.n = by->n;
        // a raw path is named as the mod wrote it
        r.registry = fr.registry, r.id = fr.id, r.raw = registry::is_raw_field(fr.field), r.field = r.raw ? by->raw : fr.field;
        r.reason = "RestartRequired: " + (r.raw ? fr.registry + "[" + fr.id + "]: raw path \"" + by->raw + "\"" : fr.text()) +
                   " is read at game start; the reloaded value applies at the next start";
        if (std::none_of(again.begin(), again.end(), [&](const auto& x) { return x.mod == r.mod && x.source == r.source && x.n == r.n && x.reason == r.reason; }))
            again.push_back(std::move(r));
    }
    // what the stage refused outside compose stays (but the data sections' own: they were read and checked again above)
    std::vector<registry::Refusal> kept;
    for (const registry::Refusal& r : g.in->pre_refused)
        if (!stale.count(r.mod + "|" + r.source)) kept.push_back(r);
    for (const auto& row : again)
        if (std::none_of(kept.begin(), kept.end(), [&](const auto& old) { return old.mod == row.mod && old.source == row.source && old.n == row.n && old.reason == row.reason; })) kept.push_back(row);
    next.refused.insert(next.refused.begin(), kept.begin(), kept.end());
    std::erase_if(next.fields, [&](const auto& kv) { return restart_field(kv.first, kv.second); });
    for (const auto& [fr, fo] : g.in->boot_fields) next.fields[fr] = fo;
    g.in->mods = std::move(mods);
    g.in->adopt_recompose = true;
    g.in->pre_refused = std::move(kept);
    g.recomposed = true;
    ++g.epoch;
    g.stage_result = std::make_shared<const registry::Result>(next);
    g.in->result = std::move(next);
    if (!g.entry_failures.empty() || !g.removal_failures.empty()) rebuild_entry_stage();
    else g.prepared.reset();  // built again at its first need (prepared_base)
}


void index_base() {
    g.kiln_of.clear();
    g.kiln_by_guid.clear();
    for (const auto& [key, guid] : g.in->ids) {
        const size_t bar = key.find('|');
        if (bar != std::string::npos && !guid.empty()) g.kiln_by_guid.emplace(key.substr(0, bar) + "|" + lower(guid), key.substr(bar + 1));
    }
    for (const auto& [key, num] : g.in->nums) {
        const size_t bar = key.find('|');
        if (bar != std::string::npos) g.kiln_of.emplace(num_key(key.substr(0, bar), num), key.substr(bar + 1));
    }
}
// Under store_mutex: install a prepared copied base.
void install_live_base(registry::stage::LiveData&& data) {
    const bool keep_rebuilt = g.recomposed || !g.entry_failures.empty() || !g.removal_failures.empty();
    g.in->base = std::move(data.base); g.in->old = std::move(data.old);
    g.in->ids = std::move(data.ids); g.in->nums = std::move(data.nums); g.in->decoded = std::move(data.decoded);
    g.in->partial_base = false;  // the whole base now
    g.prepared.reset();  // built at its first need (prepared_base)
    g.in->prepare = {};
    // Strip any front-end adoption batches added against a partial base before re-adopting against the full base. A mod left with
    // nothing goes; one with pre-stage refusals stays (a reference to an entry whose add was refused names that refusal as its cause).
    for (auto it = g.in->mods.begin(); it != g.in->mods.end();) {
        std::erase_if(it->batches, [](const registry::Batch& b) { return b.source.rfind("front-end:", 0) == 0; });
        if (it->batches.empty() && !it->code && it->refused.empty()) it = g.in->mods.erase(it);
        else ++it;
    }
    if (!keep_rebuilt) {
        // A deferred full base composes the original inputs again, before the boot writer's decisions.
        g.in->result = std::move(data.result);
        for (const auto& [ref, fo] : g.in->boot_fields) g.in->result.fields[ref] = fo;
        snapshot_stage();
    }
    // G6: the older front-ends' definitions, now that the whole base is here; live changes compose over the result with them
    if (g.in->front_end_gen) g.front_end_gen = g.in->front_end_gen();
    const bool adopted = g.in->adopt && g.in->adopt(g.in.get());
    if (!g.entry_failures.empty() || !g.removal_failures.empty() || (g.recomposed && !adopted)) {
        // Recompose the current reloaded or failure-pruned inputs over the full base instead of overwriting them with
        // start's data.result; keeps g.in->pre_refused, boot_fields, and live changes intact.
        rebuild_entry_stage();
        compose_changes();
    } else if (adopted) {
        snapshot_stage();
        if (!g.changes.empty()) compose_changes();
    } else if (!g.changes.empty()) {
        compose_changes();
    }
    index_base();
    ++g.epoch, ++g.bind_epoch;
}
// Under store_mutex (a pack application's late recomposition, whose caller holds the lock): prepare and install at once.
bool prepare_live_base() {
    if (!g.in) return false;
    if (!g.in->prepare) return true;
    registry::stage::LiveData data;
    std::string why;
    if (!g.in->prepare(&data, &why)) {
        LOGW("registry (live): base unavailable: %s", why.c_str());
        return false;
    }
    install_live_base(std::move(data));
    return true;
}
// Without store_mutex held: the first-use decode reads the archive (seconds on a cold cache) outside the store's lock, so
// the world thread's other store users and the drop-table hooks are not stalled behind it (review4 NS1). The decode reads
// the game's bytes with Kiln's own store writes taken back out (registry/pristine.h); a reinstall meanwhile discards it.
bool ensure_live_base() {
    decltype(RegistryLive::prepare) prepare;
    std::shared_ptr<RegistryLive> in;
    {
        std::lock_guard lock(store_mutex());
        if (!g.in) return false;
        if (!g.in->prepare) return true;
        prepare = g.in->prepare, in = g.in;
    }
    registry::stage::LiveData data;
    std::string why;
    if (!prepare(&data, &why)) {
        LOGW("registry (live): base unavailable: %s", why.c_str());
        return false;
    }
    std::lock_guard lock(store_mutex());
    if (g.in != in) return g.in && !g.in->prepare;
    if (g.in->prepare) install_live_base(std::move(data));
    return true;
}

// Under store_mutex. Incremental adoption extends the stage. Never snapshot live transactions into it:
// apply_changes will replay them over the new stage, and a later revert must still uncover the original.
size_t adopt_into_stage() {
    if (g.changes.empty()) return g.in->adopt(g.in.get());
    auto live = std::move(g.in->result);
    g.in->result = *g.stage_result;
    const size_t count = g.in->adopt(g.in.get());
    if (!count) g.in->result = std::move(live);
    return count;
}

// Under store_mutex, the world's one adoption (G6): the older front-ends' definitions as registry entries, before this world binds
// anything, those of the boot, of the mods' OnLoad (on a dedicated server it runs after the stage's hand-over), registered by the
// world's ready just now, and of the data packs when the begin waited for them. A data-only start's partial base already holds the
// registries its packs edit (e.g. storage), so adopt into it too. `lock`: released while a whole base is read; null: kept.
void adopt_front_ends(std::unique_lock<StoreMutex>* lock) {
    g.adopt_due = false;
    if (!(g.in && (!g.in->prepare || g.in->partial_base) && g.in->adopt)) return;
    if (g.in->front_end_gen) g.front_end_gen = g.in->front_end_gen();
    if (adopt_into_stage()) {
        snapshot_stage();
        g.prepared.reset();
        index_base();
        ++g.epoch, ++g.bind_epoch;
    }
    // spells-registry-builder (32.37): a definition whose base the partial base cannot name (an item clone of a game spell
    // in a start whose packs edit no items) is no "no entry on this build": the whole base is prepared (which adopts again),
    // so a mod's later alter of its own block or pack items finds them (More Spells' 50 refusals)
    if (g.in->partial_base && g.in->adopt_unresolved > 0) {
        const size_t unresolved = g.in->adopt_unresolved;
        // the decode reads the archive (seconds on a cold cache): outside the store's lock, as every first use's (review4 NS1;
        // a caller that holds the recursive lock keeps it); install_live_base adopts again over the whole base
        const auto t0 = std::chrono::steady_clock::now();
        if (lock) lock->unlock();
        const bool whole = ensure_live_base();
        if (lock) lock->lock();
        LOGI("registry (live): %zu front-end definition(s) name a base outside this start's partial base: the whole base %s (%lld ms)",
             unresolved, whole ? "was read and they were adopted again" : "could not be read",
             static_cast<long long>(std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count()));
    }
}
constexpr std::array kAdoptedRegistries{"items", "recipes", "creatures", "impacts", "storage", "buffs", "perks", "abilities",
                                        "loot", "drops", "skills", "stations"};  // and the ones only the registry adds to: never unknown
// Whether a definition's first values name a mod's entry ("<mod>:<name>") no registry knows. A text that only looks like one adopts
// a little early, which changes nothing.
bool names_unknown_entry(const registry::json& v) {
    if (v.is_structured()) return std::any_of(v.begin(), v.end(), &names_unknown_entry);
    if (!v.is_string()) return false;
    const auto& id = v.get_ref<const std::string&>();
    if (id.find(':') == std::string::npos || id.starts_with("game:") || id.starts_with("#")) return false;
    return std::none_of(kAdoptedRegistries.begin(), kAdoptedRegistries.end(), [&](const char* r) { return g.in->ids.count(std::string(r) + "|" + id) != 0; });
}
// A replayed package of this start puts stand-ins, values below every pack (put_stand_ins): its entries must be there before the packs.
bool replays_stand_ins() {
    return g.in && std::any_of(g.in->mods.begin(), g.in->mods.end(), [](const registry::ModInput& m) {
        return std::any_of(m.batches.begin(), m.batches.end(), [](const registry::Batch& b) {
            return std::any_of(b.edits.begin(), b.edits.end(), [](const registry::Edit& e) { return e.stand_in; });
        });
    });
}

}  // namespace

KilnOwner registry_owner() {
    std::lock_guard lock(store_mutex());
    if (!g.owner) {
        static const char kLabel[] = "kiln:registry";
        g.owner = g_api ? g_api->owner_create(KilnStr{kLabel, sizeof kLabel - 1}) : static_cast<KilnOwner>(0x7E610001);
        set_owner_label(g.owner, "registry");
    }
    return g.owner;
}

bool registry_live_prepare_entry_identities(const registry::json& fields, std::string* why) {
    const auto perks = fields.find("perks");
    if (perks == fields.end() || !perks->is_array() || perks->empty()) return true;
    const bool locked = store_locked_here();
    {
        std::lock_guard lock(store_mutex());
        if (!g.in || !g.in->prepare) return true; // the initializer reports unknown ids after preparation
        bool missing = false;
        for (const auto& perk : *perks)
            if (perk.is_string() && !g.in->ids.count("perks|" + perk.get<std::string>())) missing = true;
        if (!missing) return true;
        if (!on_live_thread()) return *why = "stable entry identities need the world registration thread", false;
        if (locked) return *why = "stable entry identities need preparation outside the store lock", false;
    }
    if (!ensure_live_base()) return *why = "stable entry identities could not be prepared", false;
    std::lock_guard lock(store_mutex());
    if (!on_live_thread()) return *why = "the world changed during stable entry identity preparation", false;
    return true;
}

bool registry_live_initialize_entry(uint32_t kind, const Entry& entry, const std::string& id,
                                    const registry::json& fields, std::string* why, const Schema* native_schema) {
    if (!registry_live_prepare_entry_identities(fields, why)) return false;
    std::lock_guard lock(store_mutex());
    const std::string registry = kind == KILN_CONTENT_ITEMS ? "items" : kind == KILN_CONTENT_RECIPES ? "recipes" : "";
    if (!g.in || !g.in->schema || !g.in->regmap || registry.empty() || !fields.is_object())
        return *why = "the stable entry mapper is unavailable", false;
    if (g.reading || g.initializing_entry) return *why = "the stable entry mapper is busy", false;
    struct Restore {
        std::string reason = std::move(g.read_reason);
        std::map<registry::FieldRef, LiveField> fields = std::move(g.read_fields);
        ~Restore() {
            g.initializing_entry = nullptr; g.initializing_schema = nullptr; g.initializing_values = nullptr;
            g.initializing_ref = {}; g.initialize_evals.clear();
            g.reading = false; g.read_reason = std::move(reason); g.read_fields = std::move(fields);
        }
    } restore;
    g.reading = true; g.initializing_entry = &entry; g.initializing_schema = native_schema; g.initializing_values = &fields;
    g.initializing_ref = {registry, id};
    // an adoption that waits for the packs: a definition that names an entry not known yet (an older front-end's perk) adopts now
    if (g.adopt_due && names_unknown_entry(fields)) adopt_front_ends(nullptr);
    const auto* rs = g.in->schema->registry(registry);
    if (!rs) return *why = "no stable registry " + registry, false;
    std::vector<std::pair<std::string, Value>> values;
    for (auto it = fields.begin(); it != fields.end(); ++it) {
        const auto* spec = rs->field(it.key());
        if (!spec || spec->read_only || spec->applies == registry::Applies::Restart)
            return *why = registry + "." + it.key() + " cannot initialize a content entry", false;
        std::string reason;
        if (g.in->regmap->mapping(registry, it.key(), &reason) != rmap::Mapping::Mapped)
            return *why = registry + "." + it.key() + ": " + reason, false;
        Value value;
        if (!registry::value_of(it.value(), *spec, false, &value, why)) return false;
        values.emplace_back(it.key(), std::move(value));
    }
    // Formula outputs depend on the final scalar inputs (level/speed). Other initializers run first.
    const auto& rows = g.in->regmap->registries.at(registry).rows;
    std::stable_sort(values.begin(), values.end(), [&](const auto& a, const auto& b) {
        return (rows.at(a.first).conv == "formula") < (rows.at(b.first).conv == "formula");
    });
    for (const auto& [field, value] : values) {
        registry::FieldOutcome fo; registry::ChainRow row;
        row.op.set = true; row.op.value = value; row.mod = id.substr(0, id.find(':')); row.source = "entry initialization";
        fo.chain.push_back(std::move(row));
        g.read_reason.clear(); g.initialize_evals.clear();
        bind({registry, id, field}, fo);
        if (!g.read_reason.empty()) return *why = g.read_reason, false;
        if (g.initialize_evals.empty()) return *why = registry + "." + field + " has no entry initializer", false;
        for (const auto& [address, eval] : g.initialize_evals) {
            SlotBytes before{}, after{};
            if (!rd(address, before.data(), eval.first)) return *why = registry + "." + field + " is unreadable", false;
            if (!eval.second(before.data(), eval.first, after.data(), why)) return false;
            std::memcpy(reinterpret_cast<void*>(address), after.data(), eval.first);
        }
    }
    return true;
}

uint64_t registry_live_prepared_builds() { return g_prepared_builds.load(); }

void registry_live_install(RegistryLive in) {
    std::shared_ptr<const registry::Result> old_reported, old_pending;
    std::lock_guard lock(store_mutex());
    if (g.world) fog_disarm();
    g.in = std::make_shared<RegistryLive>(std::move(in));
    if (!g.in->schema) g.in->schema = std::make_shared<const registry::Schema>(registry_schema());
    if (!g.in->regmap) g.in->regmap = std::make_shared<const rmap::RegMap>();
    ++g.epoch, ++g.bind_epoch;
    snapshot_stage();
    g.entry_catalog = g.stage_result->definitions;
    g.entry_failures.clear(); g.removal_failures.clear();
    g.prepared.reset();  // the second index of the base: built at the first live change's need (prepared_base), never at install
    g.fields.clear(); g.pending_tables.clear(); g.table_fields.clear(); g.table_addrs.clear();
    g.cfg_adds.clear(); g.row_adds.clear(); g.add_layered.clear(); g.row_lists.clear(); g.list_copies.clear(); g.row_cells.clear();
    g.standin_fields.clear(); g.standin_tables.clear(); g.standin_out.clear();
    g.standin_partial.clear(); g.standin_kept_out.clear();
    g.changes.clear(); g.dead.clear(); g.world = 0; g.world_kind = KILN_WORLD_KINDS; g.front_end_gen = 0; g.adopt_due = false;
    { std::lock_guard retiring(g_retiring_mu); g_retiring.clear(); }

    index_base();
    g.hashes.clear();
    g.applied = false;
    g.recomposed = false;
    g.start_raw.clear();
    for (const auto& m : g.in->mods)
        for (const auto& bt : m.batches)
            for (const auto& e : bt.edits)
                for (const auto& rw : e.raw) g.start_raw.insert(e.registry + "#raw:" + rw.key);
    for (const auto& [fr, fo] : g.in->boot_fields)
        if (registry::is_raw_field(fr.field)) g.start_raw.insert(fr.registry + "#" + fr.field);
    old_reported = std::move(g.reported);
    old_pending = std::move(g.pending);
    g.have_report = false;
    g.pending_set = false;
    g.pending_application = false;
    g.pending_change = false;
    g.report_owed = false;
    g.change_report_immediate = false;
    g.report_owed_at = 0;
    g.tables_changed = false;
    g.tables_changed_at = 0;
    g.tables_changed_count = 0;
    g.defer_table_bind = false;
    g.bg_report_dirty = false;
    g.bg_report_immediate = false;
    g.bg_report_running = false;
    g.bg_report_first_at = 0;
    g.bg_report_last_at = 0;
    ++g.bg_report_token;
    g.bg_report_triggers = kTriggerNone;
    g.bg_report_tables = 0;
    g.late_trigger_field.clear();
    g.report_trigger_logged.clear();
    g.skipped_logged = 0;
    g.slot_places.clear();
    g.late_gen = g.late_at = g.late_wait = 0;
    g.late_slots.clear();
    g.late_next = 0;
    g.late_rebuilds = 0;
    g.owner_names.clear();
    g.not_read_pending.clear();
    if (g.in && g.in->regmap) {
        for (const auto& [reg, rm] : g.in->regmap->registries) {
            for (const auto& [field, row] : rm.rows) {
                if (row.state != rmap::RowState::Mapped || row.read != rmap::Read::Never) continue;
                if (reg == "fog" && fog_height_field(field)) continue;  // live fog applies height fog every frame
                if (g.in->not_read_logged.count(reg + "." + field)) continue;
                g.not_read_pending[reg].insert(field);
            }
        }
    }
}

namespace {
using PendingNotRead = std::unordered_map<std::string, std::unordered_set<std::string>>;

std::string match_pending_not_read(const PendingNotRead& pending, const std::string& registry, const std::string& field) {
    const auto it = pending.find(registry);
    if (it == pending.end() || field.empty()) return {};
    if (field.find('[') == std::string::npos) return it->second.count(field) ? field : std::string();
    const std::string gf = registry::generic_path(field);
    return it->second.count(gf) ? gf : std::string();
}

// Checks only the edits in this turn's batches. Zero string allocations and zero result.fields scan when no edit targets
// a still-unlogged read-"never" field.
std::vector<std::string> collect_not_read_hits(const PendingNotRead& pending, const std::vector<const registry::Batch*>& batches,
                                               const registry::Result& result) {
    if (pending.empty() || batches.empty()) return {};
    PendingNotRead candidates;
    for (const registry::Batch* b : batches) {
        if (!b) continue;
        for (const registry::Edit& e : b->edits) {
            if (!e.raw.empty() || e.entry != registry::EntryOp::None) continue;
            std::string m;
            if (e.element.on) {
                const std::string path = e.element.leaf.empty() ? e.element.list : e.element.list + "[]." + e.element.leaf;
                m = match_pending_not_read(pending, e.registry, path);
            } else {
                m = match_pending_not_read(pending, e.registry, e.field);
            }
            if (!m.empty()) candidates[e.registry].insert(std::move(m));
        }
    }
    if (candidates.empty()) return {};
    std::vector<std::string> out;
    for (const auto& [ref, fo] : result.fields) {
        if (candidates.empty()) break;
        const auto it = candidates.find(ref.registry);
        if (it == candidates.end() || registry::is_raw_field(ref.field)) continue;
        const std::string m = match_pending_not_read(candidates, ref.registry, ref.field);
        if (m.empty()) continue;
        if (std::none_of(fo.chain.begin(), fo.chain.end(), [](const ChainRow& c) { return c.kind == registry::WriterKind::Registry; }))
            continue;
        out.push_back(ref.registry + "." + m);
        it->second.erase(m);
        if (it->second.empty()) candidates.erase(it);
    }
    return out;
}

void log_not_read_ready(const std::vector<std::string>& hits) {
    if (hits.empty() || g.not_read_pending.empty()) return;
    for (const std::string& q : hits) {
        const auto dot = q.find('.');
        if (dot == std::string::npos) continue;
        const auto it = g.not_read_pending.find(q.substr(0, dot));
        if (it == g.not_read_pending.end()) continue;
        if (!it->second.erase(q.substr(dot + 1))) continue;
        if (it->second.empty()) g.not_read_pending.erase(it);
        LOGW("registry: %s: edit accepted, but this game version does not read this field", q.c_str());
    }
}

void log_not_read_fields_all() {
    if (g.not_read_pending.empty() || !g.in) return;
    std::vector<std::string> hits;
    for (const auto& [ref, fo] : g.in->result.fields) {
        if (g.not_read_pending.empty()) break;
        if (registry::is_raw_field(ref.field)) continue;
        const std::string m = match_pending_not_read(g.not_read_pending, ref.registry, ref.field);
        if (m.empty()) continue;
        if (std::none_of(fo.chain.begin(), fo.chain.end(), [](const ChainRow& c) { return c.kind == registry::WriterKind::Registry; }))
            continue;
        hits.push_back(ref.registry + "." + m);
    }
    log_not_read_ready(hits);
}
}  // namespace

std::shared_ptr<const registry::Schema> registry_live_schema() {
    std::lock_guard lock(store_mutex());
    return g.in ? g.in->schema : nullptr;
}

// Whether the sections name anything the base does not hold (dev.32 round 3, start speed: a data-only start's base holds what its
// edits change): a field it has no values of ("<registry>.<field>" not in decoded), a registry none of whose fields it holds
// (an entry add or remove, a selector's entries), a raw member path. Such a composition needs the whole base first.
bool outside_base(const std::vector<RegistrySection>& sections) {
    std::set<std::string> regs;
    for (const std::string& d : g.in->decoded) regs.insert(d.substr(0, d.find('.')));
    auto holds = [&](const std::string& reg, const std::string& field) { return g.in->decoded.count(reg + "." + field) != 0; };
    for (const RegistrySection& s : sections)
        for (const registry::Batch& b : s.batches)
            for (const registry::Edit& e : b.edits) {
                if (!e.raw.empty() || !regs.count(e.registry)) return true;
                if (e.entry == registry::EntryOp::None && !holds(e.registry, e.element.on ? e.element.list : e.field)) return true;
                if (e.select.where.is_object())
                    for (const auto& [f, cond] : e.select.where.items())
                        if (!holds(e.registry, f)) return true;
            }
    return false;
}

void registry_live_apply(const std::vector<RegistrySection>& sections, const registry::Schema* schema) {
    // the world's adoption waited for these packs' definitions (registry_live_world_begin): before anything is composed over it
    if (g.adopt_due) adopt_front_ends(nullptr);
    if (!g.in || g.in->schema.get() != schema) return;
    // a base that waits for a first use (a start with no registry work, a front-end-only or data-only start): prepared before a
    // composition over these sections only when they name what it does not hold (a data-only start's own sections never do)
    const bool late = bool(g.in->prepare) && !sections.empty() && (!g.in->partial_base || outside_base(sections));
    if (late && !prepare_live_base()) return;
    std::map<std::string, uint64_t> hashes;
    for (const RegistrySection& s : sections) hashes[s.rel] = s.hash;
    g.refused.clear(), g.refused_keys.clear();
    if (!g.in->rollback.empty() && (late || (g.applied && hashes != g.hashes))) {
        // registry-rollback: this start runs on a rolled-back plan's edits; a section's change is not composed over them
        // (the first application of a late base: the stage already named the mods the plan leaves out, registry.json rollback.leftOut)
        for (const RegistrySection& s : sections) {
            const auto h = g.hashes.find(s.rel);
            if (!g.applied || (h != g.hashes.end() && h->second == s.hash)) continue;
            registry::Refusal r;
            r.mod = s.mod, r.source = s.source;
            r.reason = "RestartRequired: this start runs on the rolled-back registry plan " + g.in->rollback.substr(0, 12) +
                       "; a data pack's registry section change applies after the rollback is cleared (kilnctl registry rollback --clear) and a restart";
            g.refused.push_back(std::move(r));
        }
        LOGW("registry: a data pack's registry section changed, but this start runs on a rolled-back plan: not composed again");
    } else if (late || (g.applied && hashes != g.hashes)) {
        LOGI("registry: a data pack's registry section changed: composing the registry again");
        recompose(sections);
    }
    g.hashes = std::move(hashes);
    g.section_of.clear();
    for (const RegistrySection& s : sections) g.section_of[s.rel] = {s.mod, s.source};
    g.applied = true;
    pump_retiring();
    const ApplyOutcome applied = apply_changes(0, true, true);
    if (!applied.error.empty()) LOGW("registry (live): writing: %s", applied.error.c_str());
    log_not_read_fields_all();
}

namespace {
// A report goes to the stage (registry.json, the generation) in the order the reports were built, whichever thread delivers it
// (the world tick's publish, or the off-tick builder of a landed turn's report): a report older than one delivered is dropped.
std::mutex g_deliver_mu;  // held while one report goes to the stage, never with store_mutex
uint64_t g_delivered_seq = 0;
// Serializes off-tick sliced report builds (registry_live_build_report and post_live_report jobs) so two off-tick
// builders never clobber g.runtime / g.boot_written across unlocked slice gaps. Lock order: g_build_mu -> store_mutex();
// released before deliver() (g_deliver_mu); never acquired by the world thread.
std::mutex g_build_mu;
// In-flight synchronous deliver() calls popped from g.pending on the tick with application=true (WORLDLOAD):
// prevents a concurrent off-tick report from acquiring a higher seq and suppressing a pending WORLDLOAD delivery.
std::atomic<uint32_t> g_pending_app_deliver{0};
// In-flight changed() deliver() calls (from registry_live_publish or build_report_sliced(true)):
// prevents a lower-priority off-tick report(false) refresh from acquiring a higher seq and suppressing a generation bump.
std::atomic<uint32_t> g_pending_change_deliver{0};
struct DeliverCountGuard {
    std::atomic<uint32_t>* counter = nullptr;
    void reset() {
        if (counter) {
            counter->fetch_sub(1, std::memory_order_acq_rel);
            counter = nullptr;
        }
    }
    ~DeliverCountGuard() { reset(); }
};
void deliver(uint64_t seq, const decltype(RegistryLive::report)& fn, const std::shared_ptr<const registry::Result>& snap, bool application) {
    if (!snap) return;
    std::lock_guard lock(g_deliver_mu);
    if (seq <= g_delivered_seq) return;
    g_delivered_seq = seq;
    registry::Result copy = *snap;
    fn(std::move(copy), application);
}

// Sliced off-tick report builder shared by registry_live_build_report() (as_change=true, bumps generation via changed())
// and background table/late-write refreshes posted through RegistryLive::post_live_report (as_change=false, report(..., false)).
// Holds store_mutex() only for kReportSlice items at a time and yields between slices so neither DefaultInventoryAcquire
// nor client Pre stalls on the lock. Returns false if the live state moved mid-build.
bool build_report_sliced(bool as_change, uint32_t trigger = kTriggerNone, uint32_t tables = 0, const std::string& late_field = {}) {
    std::unique_lock<std::mutex> build_lock(g_build_mu);
    uint64_t epoch = 0, bind = 0, gen = 0, start_seq = 0;
    registry::Result r;
    std::shared_ptr<const registry::Schema> schema;
    std::map<std::string, std::string> standin_out, standin_partial;
    std::set<std::pair<std::string, registry::FieldRef>> standin_kept_out;
    {
        std::lock_guard lock(store_mutex());
        if (as_change) {
            if (!g.in || !g.report_owed) return true;
            if ((g.pending_set && g.pending_application) || g_pending_app_deliver.load(std::memory_order_acquire) != 0) return false;
        } else {
            if (!g.in || !g.have_report) return true;
            if (g.pending_set || g.report_owed || g_pending_app_deliver.load(std::memory_order_acquire) != 0 ||
                g_pending_change_deliver.load(std::memory_order_acquire) != 0) return false;
        }
        // as report(): this report asks kiln.assets' run-time write records again when a row needs a name (sfi R3), never the
        // last report's (emptied after it, or taken before the writes this report shows) (review-int)
        g.runtime_asked = false, g.runtime = {};
        epoch = g.epoch, bind = g.bind_epoch, gen = store_generation(), start_seq = g.report_seq;
        schema = g.in->schema;
        r.lines = g.in->result.lines, r.refused = g.in->result.refused, r.added = g.in->result.added, r.removed = g.in->result.removed;
        r.definitions = g.in->result.definitions, r.removals = g.in->result.removals, r.game_texts = g.in->result.game_texts;
        standin_out = g.standin_out;
        standin_kept_out = g.standin_kept_out;
        standin_partial = g.standin_partial;
        g.boot_written.clear();
        for (const registry::OldWrite& w : g.in->old)
            if (w.kind == registry::WriterKind::OldPatch) g.boot_written.insert({w.field.registry, w.field.id});
    }
    auto moved = [&] {
        if (!g.in || g.epoch != epoch || g.bind_epoch != bind || store_generation() != gen) return true;
        if (g.report_seq != start_seq || g_pending_app_deliver.load(std::memory_order_acquire) != 0) return true;
        if (as_change) return !g.report_owed || (g.pending_set && g.pending_application);
        return !g.have_report || g.pending_set || g.report_owed || g_pending_change_deliver.load(std::memory_order_acquire) != 0;
    };
    // 1. Copy composed fields in slices.
    {
        std::map<registry::FieldRef, registry::FieldOutcome>::const_iterator it;
        bool first = true;
        for (;;) {
            if (!first) std::this_thread::yield();
            std::lock_guard lock(store_mutex());
            if (moved()) return false;
            if (first) it = g.in->result.fields.begin(), first = false;
            for (size_t n = 0; it != g.in->result.fields.end() && n < kReportSlice; ++it, ++n)
                r.fields.emplace_hint(r.fields.end(), *it);
            if (it == g.in->result.fields.end()) break;
        }
    }
    // 2. Apply stand-in refusal/partial adjustments off-lock (parity with report()).
    if (schema) apply_standin_report(r, *schema, standin_out, standin_kept_out, standin_partial);
    const EntryRefSet added_entries(r.added.begin(), r.added.end());
    if (g_report_slice_gap) g_report_slice_gap();

    struct WaitingField {
        registry::FieldRef ref;
        std::string waiting, waiting_by, waiting_of;
    };
    std::vector<WaitingField> waiting;
    std::vector<LateSlot> late;
    std::unordered_map<uintptr_t, std::string> places;

    // 3. Evaluate live_row() over g.fields in slices.
    {
        std::map<registry::FieldRef, LiveField>::const_iterator f;
        bool first = true;
        for (;;) {
            if (!first) {
                if (g_report_slice_gap) g_report_slice_gap();
                std::this_thread::yield();
            }
            std::lock_guard lock(store_mutex());
            if (moved()) return false;
            if (first) f = g.fields.begin(), first = false;
            for (size_t n = 0; f != g.fields.end() && n < kReportSlice; ++f, ++n) {
                live_row(r, f->first, f->second, added_entries);
                const std::string text = f->first.text();
                for (const LiveSlot& slot : f->second.slots) {
                    late.push_back({slot.addr, slot.size, 0});
                    places.insert_or_assign(slot.addr, text);
                }
                if (!f->second.waiting.empty())
                    waiting.push_back({f->first, f->second.waiting, f->second.waiting_by, f->second.waiting_of});
            }
            if (f == g.fields.end()) break;
        }
    }
    // 4. Evaluate live_row() over stand-in-only fields in slices (parity with report()).
    {
        std::map<registry::FieldRef, LiveField>::const_iterator sf;
        bool first = true;
        for (;;) {
            if (!first) std::this_thread::yield();
            std::lock_guard lock(store_mutex());
            if (moved()) return false;
            if (first) sf = g.standin_fields.begin(), first = false;
            for (size_t n = 0; sf != g.standin_fields.end() && n < kReportSlice; ++sf, ++n) {
                if (!g.fields.count(sf->first)) live_row(r, sf->first, sf->second, added_entries);
                const std::string text = sf->first.text();
                for (const LiveSlot& slot : sf->second.slots) places.insert_or_assign(slot.addr, text);
            }
            if (sf == g.standin_fields.end()) break;
        }
    }
    // 5. late_seen's look, a slice at a time.
    std::sort(late.begin(), late.end(), [](const LateSlot& a, const LateSlot& b) { return a.addr != b.addr ? a.addr < b.addr : a.size < b.size; });
    late.erase(std::unique(late.begin(), late.end(), [](const LateSlot& a, const LateSlot& b) { return a.addr == b.addr && a.size == b.size; }), late.end());
    for (size_t i = 0; i < late.size(); i += kReportSlice) {
        if (i > 0) std::this_thread::yield();
        std::lock_guard lock(store_mutex());
        if (moved()) return false;
        for (size_t j = i; j < std::min(late.size(), i + kReportSlice); ++j) late[j].sig = late_signature(late[j].addr, late[j].size);
    }
    // 6. report()'s tail under the lock; the copy registry_live_result keeps is made outside it.
    std::vector<StoreSkipped> skipped;
    size_t first = 0, live_end = 0;
    {
        std::lock_guard lock(store_mutex());
        if (moved()) return false;
        if (g.world && g.in->record_entry) for (const auto& [entry, body] : g.in->entry_bodies) {
            auto values = body.value("registryFields", registry::json::object());
            for (auto it = r.fields.lower_bound({entry.registry, entry.id, ""}); it != r.fields.end() && it->first.registry == entry.registry && it->first.id == entry.id; ++it)
                if (!registry::is_raw_field(it->first.field) && values.contains(it->first.field)) values[it->first.field] = it->second.result.to_json();
            g.in->record_entry(entry, values);
        }
        // review-abil: waiting timing moments (parity with report()).
        for (const WaitingField& w : waiting) {
            const auto fo = r.fields.find(w.ref);
            if (fo == r.fields.end()) continue;
            fo->second.result = Value{}, fo->second.winner = w.waiting_by;
            registry::Line line;
            line.field = w.ref, line.kind = registry::LineKind::Overridden, line.winner = w.waiting_by, line.loser = w.waiting_of;
            line.text = w.ref.text() + ": " + w.waiting + "; " + (w.waiting_of.empty() ? std::string("its edit") : w.waiting_of + "'s edit") +
                        " waits and writes nothing until one of the moment's events is free again";
            r.lines.push_back(std::move(line));
        }
        fog_report(r);
        first = r.refused.size();
        for (const registry::Refusal& x : g.refused) r.refused.push_back(x);
        live_end = r.refused.size();
        skipped = store_skipped();
        for (auto& [addr, place] : places) g.slot_places.insert_or_assign(addr, std::move(place));
        for (const StoreSkipped& s : skipped) {
            registry::Refusal x;
            x.mod = s.mod, x.source = s.source, x.reason = skipped_text(s);
            r.refused.push_back(std::move(x));
        }
    }
    auto snap = std::make_shared<const registry::Result>(std::move(r));
    std::shared_ptr<const registry::Result> old_reported;
    uint64_t seq = 0;
    decltype(RegistryLive::report) fn;
    bool application = false;
    DeliverCountGuard change_guard;
    {
        std::lock_guard lock(store_mutex());
        if (moved() || store_skipped_count() != skipped.size()) return false;
        size_t logged = 0;
        const size_t from_skipped = live_end + std::min(g.skipped_logged, skipped.size());
        for (size_t i = first; i < snap->refused.size() && logged < 50; ++i) {
            if (i >= live_end && i < from_skipped) continue;
            logf(registry::client_only_skip(snap->refused[i]) ? KILN_LOG_INFO : KILN_LOG_WARN,
                 "registry (live): %s%s", snap->refused[i].mod.empty() ? "" : (snap->refused[i].mod + ": ").c_str(), snap->refused[i].reason.c_str());
            ++logged;
        }
        const size_t to_log = (live_end - first) + (skipped.size() - std::min(g.skipped_logged, skipped.size()));
        if (to_log > 50) logf(std::all_of(snap->refused.begin() + first, snap->refused.end(), registry::client_only_skip) ? KILN_LOG_INFO : KILN_LOG_WARN,
                             "registry (live): ... and %zu more (state/registry.json)", to_log - 50);
        g.skipped_logged = skipped.size();
        // Do not clear g.tables_changed here: registry_live_publish() checks failed_drop_exclusions(true) before clearing it.
        uint32_t effective_trigger = trigger ? trigger : (as_change ? kTriggerReportOwed : kTriggerApply);
        uint32_t effective_tables = tables;
        std::string effective_late = late_field;
        if (g.bg_report_dirty) {
            effective_trigger |= g.bg_report_triggers;
            effective_tables += g.bg_report_tables;
            if (effective_late.empty() && !g.late_trigger_field.empty()) effective_late = g.late_trigger_field;
        }
        g.bg_report_dirty = false;
        g.bg_report_immediate = false;
        g.bg_report_triggers = kTriggerNone;
        g.bg_report_tables = 0;
        g.late_trigger_field.clear();
        log_report_pass(effective_trigger, effective_tables, effective_late, snap->fields.size(), true);
        old_reported = std::move(g.reported);
        g.reported = snap;
        g.have_report = true;
        g.late_slots = std::move(late);
        g.late_next = g.late_slots.size();
        g.late_gen = store_generation();
        g.late_at = g_registry_now_ms();
        g.runtime_asked = false;
        g.runtime = {};  // the records this report asked for go with it, as report()'s
        seq = ++g.report_seq;
        if (as_change) {
            g.report_owed = false;
            g.change_report_immediate = false;
            g.report_owed_at = 0;
            const bool change = bool(g.in->changed);
            fn = change ? g.in->changed : g.in->report;
            application = change && g.world != 0;
            if (fn && change) {
                g_pending_change_deliver.fetch_add(1, std::memory_order_acq_rel);
                change_guard.counter = &g_pending_change_deliver;
            }
        } else {
            fn = g.in->report;
            application = false;
        }
    }
    build_lock.unlock();
    old_reported.reset();  // destroy superseded Result outside store_mutex and g_build_mu
    if (fn) deliver(seq, fn, snap, application);
    return true;
}
}  // namespace

void registry_live_publish() {
    fog_gate_pump();
    decltype(RegistryLive::report) fn;
    std::shared_ptr<const registry::Result> r;
    bool application = false;
    uint64_t seq = 0;
    DeliverCountGuard app_guard, change_guard;
    decltype(RegistryLive::post_live_report) post_bg;
    std::function<void()> bg_job;
    {
        std::lock_guard lock(store_mutex());
        if (!on_live_thread()) return; // keep retirement and publication queued for the world's next tick
        if (g.in && pump_retiring()) {
            if (g.world) {
                const ApplyOutcome cleanup = apply_changes(0, false, false, false);
                if (!cleanup.error.empty()) LOGW("registry (live): owner cleanup: %s", cleanup.error.c_str());
            } else {
                compose_changes();
                sync_live_lore_texts();
                queue_change_report();
            }
        }
        // A new client must not see even one snapshot of a process owner retired before this tick.
        if (g_fog_refresh && g.applied) fog_written();
        if (g.world && g.adopt_due) {  // the packs' application never reached registry_live_apply (it failed): adopt now
            adopt_front_ends(nullptr);
            const ApplyOutcome adopted = apply_changes(0, false, false, false);
            if (!adopted.error.empty()) LOGW("registry (live): late front-end adoption: %s", adopted.error.c_str());
        }
        if (g.world && g.applied && g.in && (!g.in->prepare || g.in->partial_base) && g.in->adopt && g.in->front_end_gen) {
            const uint64_t fg = g.in->front_end_gen();
            if (fg != g.front_end_gen) {
                g.front_end_gen = fg;
                const bool adopted_now = adopt_into_stage();
                // a base the partial base cannot name: the whole base, which adopts again (as at a world's begin)
                if (g.in->partial_base && g.in->adopt_unresolved > 0 && prepare_live_base()) ++g.epoch, ++g.bind_epoch;
                if (adopted_now) {
                    snapshot_stage();
                    g.prepared.reset();
                    index_base();
                    ++g.epoch, ++g.bind_epoch;
                    const ApplyOutcome adopted = apply_changes(0, false, false, false);
                    if (!adopted.error.empty()) LOGW("registry (live): late front-end adoption: %s", adopted.error.c_str());
                }
            }
        }
        if (g.in) refresh_drop_appends();  // G6b: before the report below, which then lists the appended stacks
        application = g.pending_set && g.pending_application;
        const bool async_reports = g.in && bool(g.in->post_live_report);
        // Refresh only on a change in confirmation, never for every new weather sample. Like late writes,
        // the refresh must not emit another world generation or a change event.
        if (g.in && g.reported && !g.pending_set && !g.report_owed && !g.bg_report_running && !g.bg_report_dirty &&
            !g.tables_changed && std::any_of(g.reported->fog_samples.begin(), g.reported->fog_samples.end(), [](const auto& row) {
                return row.second.value.has_value() != fog_sample(row.first).has_value();
            })) {
            if (async_reports) {
                g.bg_report_dirty = g.bg_report_immediate = true;
                g.bg_report_triggers |= kTriggerApply;
            } else report(false);
        }
        if (g.tables_changed && g.have_report) {
            if (refuse_removals(failed_drop_exclusions(true))) {
                const bool changed = g.pending_change;
                const auto rollback = apply_changes(std::set<uint64_t>{}, true, false, false, nullptr, false);
                g.pending_change = changed; // a late table refresh never emits another world event/generation
                if (!rollback.error.empty()) LOGW("registry (live): drop exclusion rollback unverified: %s", rollback.error.c_str());
            } else if (async_reports) {
                const uint64_t now = g_registry_now_ms();
                const uint64_t changed_at = g.tables_changed_at ? g.tables_changed_at : now;
                const uint32_t tbls = std::max<uint32_t>(std::exchange(g.tables_changed_count, 0), 1u);
                g.tables_changed = false;
                g.tables_changed_at = 0;
                if (!g.bg_report_dirty) {
                    g.bg_report_first_at = changed_at;
                    g.bg_report_last_at = changed_at;
                } else {
                    g.bg_report_last_at = std::max(g.bg_report_last_at, changed_at);
                }
                g.bg_report_dirty = true;
                g.bg_report_triggers |= kTriggerTablesChanged;
                g.bg_report_tables += tbls;
            } else {
                const uint32_t tbls = std::max<uint32_t>(std::exchange(g.tables_changed_count, 0), 1u);
                report(false, kTriggerTablesChanged, tbls);
            }
        }
        // a landed turn's report not built off the world thread in time (no worker asked for it), or an immediate
        // live change report queued by queue_change_report(): built off-tick when post_live_report is wired, else on the tick
        bool post_owed = false;
        if (g.report_owed && g.in) {
            const uint64_t now_owed = g_registry_now_ms();
            const bool overdue = now_owed >= g.report_owed_at && now_owed - g.report_owed_at >= kReportOwedMs;
            if (g.change_report_immediate || overdue) {
                if (async_reports) {
                    if (!g.bg_report_running && !g.pending_set && g_pending_app_deliver.load(std::memory_order_acquire) == 0) {
                        g.report_owed_at = now_owed;
                        g.change_report_immediate = false;
                        post_owed = true;
                    }
                } else if (overdue) {
                    LOGI("registry (live): a landed turn's registry.json was not built off the world thread in %llu s: built on the world tick",
                         static_cast<unsigned long long>(kReportOwedMs / 1000));
                    queue_change_report();
                } else {
                    queue_change_report();
                }
            }
        }
        late_check();  // writes made after the last report (registry-followups 1): a look every 2-10 s, a batch of slots a tick
        if (g_tool_wear_due) tool_wear_written();  // G11b: a hand-over to kiln.items that waited for the tick thread
        if (g_action_speed_due) action_speed_written();  // attr-gear: a hand-over to kiln.combat that waited for the tick thread
        if (g_vis_range_due) visibility_range_written();  // dev.33.37: a hand-over to kiln.world.relevance that waited for the tick thread
        if (g_catch_count_due) catch_count_written();     // 1.0: the same for kiln.fishing
        if (g_mod_bonus_due) mod_bonus_written();        // lane modattr-equip: the same for mod attribute bonuses

        if (async_reports && !g.bg_report_running && !g.pending_set) {
            bool launch_change = post_owed;
            bool launch_refresh = false;
            if (!launch_change && g.bg_report_dirty && !g.report_owed &&
                g_pending_app_deliver.load(std::memory_order_acquire) == 0 &&
                g_pending_change_deliver.load(std::memory_order_acquire) == 0) {
                const uint64_t now = g_registry_now_ms();
                const bool quiet = now >= g.bg_report_last_at && (now - g.bg_report_last_at >= kTableReportDebounceMs);
                const bool maxed = now >= g.bg_report_first_at && (now - g.bg_report_first_at >= kTableReportMaxWaitMs);
                if (g.bg_report_immediate || quiet || maxed) launch_refresh = true;
            }
            if (launch_change || launch_refresh) {
                g.bg_report_running = true;
                const uint64_t token = ++g.bg_report_token;
                const uint64_t launch_seq = g.report_seq;
                uint32_t trigger = kTriggerReportOwed;
                uint32_t tables = 0;
                std::string late_field;
                if (launch_refresh) {
                    g.bg_report_dirty = false;
                    g.bg_report_immediate = false;
                    trigger = std::exchange(g.bg_report_triggers, kTriggerNone);
                    if (!trigger) trigger = kTriggerApply;
                    tables = std::exchange(g.bg_report_tables, 0);
                    late_field = std::exchange(g.late_trigger_field, {});
                }
                post_bg = g.in->post_live_report;
                struct BgGuard {
                    uint64_t token = 0;
                    uint64_t launch_seq = 0;
                    bool launch_change = false;
                    uint32_t trigger = kTriggerNone;
                    uint32_t tables = 0;
                    std::string late_field;
                    bool done = false;
                    bool stale_before_run() const {
                        std::lock_guard lock(store_mutex());
                        if (g.bg_report_token != token) return true;
                        if (launch_change) return !g.report_owed;
                        return g.report_seq != launch_seq || g.report_owed;
                    }
                    void finish(bool retry) {
                        if (done) return;
                        done = true;
                        std::lock_guard lock(store_mutex());
                        if (g.bg_report_token != token) return;
                        g.bg_report_running = false;
                        if (!retry || !g.in) return;
                        if (launch_change) {
                            // Preserve prompt retry on the next tick when an aborted or dropped change report is
                            // still owed, instead of waiting another kReportOwedMs.
                            if (g.report_owed) g.change_report_immediate = true;
                            return;
                        }
                        // Skip re-queuing if a newer report already landed or a higher-priority change report is owed.
                        if (g.have_report && g.report_seq == launch_seq && !g.report_owed) {
                            const uint64_t now = g_registry_now_ms();
                            if (!g.bg_report_dirty) g.bg_report_first_at = now;
                            g.bg_report_last_at = now;
                            g.bg_report_dirty = true;
                            g.bg_report_triggers |= trigger;
                            g.bg_report_tables += tables;
                            if (g.late_trigger_field.empty() && !late_field.empty()) g.late_trigger_field = late_field;
                        }
                    }
                    ~BgGuard() { finish(true); }
                };
                auto guard = std::make_shared<BgGuard>();
                guard->token = token;
                guard->launch_seq = launch_seq;
                guard->launch_change = launch_change;
                guard->trigger = trigger;
                guard->tables = tables;
                guard->late_field = late_field;
                bg_job = [guard = std::move(guard), launch_change, trigger, tables, late_field = std::move(late_field)]() mutable {
                    if (guard->stale_before_run()) {
                        guard->finish(false);
                        return;
                    }
                    bool ok = false;
                    try {
                        ok = build_report_sliced(launch_change, trigger, tables, late_field);
                    } catch (...) {
                        guard->finish(false);
                        throw;
                    }
                    guard->finish(!ok);
                };
            }
        }

        if (g.in && g.pending_set) {
            const bool change = !application && g.pending_change && bool(g.in->changed);
            // Never let a lower-priority report(false) overtake an in-flight changed() or WORLDLOAD delivery and swallow its seq.
            const bool defer_lower =
                (!application && g_pending_app_deliver.load(std::memory_order_acquire) != 0) ||
                (!application && !change && g_pending_change_deliver.load(std::memory_order_acquire) != 0);
            if (!defer_lower) {
                r = std::move(g.pending);
                seq = g.pending_seq;
                fn = change ? g.in->changed : g.in->report;
                if (change) application = g.world != 0; // changed() receives world presence, never a ready-event request
                g.pending_set = false;
                g.pending_application = false;
                g.pending_change = false;
                if (fn && application && !change) {
                    g_pending_app_deliver.fetch_add(1, std::memory_order_acq_rel);
                    app_guard.counter = &g_pending_app_deliver;
                } else if (fn && change) {
                    g_pending_change_deliver.fetch_add(1, std::memory_order_acq_rel);
                    change_guard.counter = &g_pending_change_deliver;
                }
            }
        }
    }
    if (fn) {
        deliver(seq, fn, r, application);  // registry.json: the stage runner's writer makes it, with no lock of kiln.content's held
        app_guard.reset();
        change_guard.reset();
    }
    if (post_bg && bg_job) post_bg(std::move(bg_job));
}

void registry_live_table(const Entry& table) {
    std::lock_guard lock(store_mutex());
    if (!g.in || g.defer_table_bind) return;
    const std::string guid = lower(guid_text(table.guid));
    std::vector<registry::FieldRef> fields = g.pending_tables.take(guid);
    // bound before: its layers come off the stacks they are on (the game may read other stacks now) and go on again
    if (auto it = g.table_fields.find(guid); it != g.table_fields.end()) {
        for (const registry::FieldRef& f : it->second)
            if (std::find(fields.begin(), fields.end(), f) == fields.end()) fields.push_back(f);
        g.table_fields.erase(it);
    }
    if (auto it = g.table_addrs.find(guid); it != g.table_addrs.end()) {
        for (uintptr_t a : it->second) store_drop(registry_owner(), a);
        g.table_addrs.erase(it);
    }
    for (const registry::FieldRef& f : fields) {
        g.fields.erase(f);
        if (auto it = g.in->result.fields.find(f); it != g.in->result.fields.end()) bind(f, it->second);
    }
    if (!fields.empty()) {
        ++g.bind_epoch;
        g.tables_changed = true;
        g.tables_changed_at = g_registry_now_ms();
        ++g.tables_changed_count;
    }
}

// J3c: the stand-ins of a drop table the world loads now, before its old rules apply (a rule's op is computed on them)
void registry_live_table_stand_ins(const Entry& table) {
    std::lock_guard lock(store_mutex());
    if (!g.in || g.standin_tables.empty()) return;
    const std::string guid = lower(guid_text(table.guid));
    std::map<std::string, std::vector<registry::FieldRef>> by;
    std::erase_if(g.standin_tables, [&](const auto& p) {
        if (lower(p.second.guid) != guid) return false;
        by[p.first].push_back(p.second.field);
        return true;
    });
    if (by.empty()) return;
    for (const std::string& mod : plan_order(by)) put_package(mod, by[mod], true);
    ++g.bind_epoch;
}

void drops_table_loaded(const Entry& table) {
    std::lock_guard lock(store_mutex());
    registry_live_table_stand_ins(table);
    {
        struct Defer {
            bool prev;
            Defer() : prev(g.defer_table_bind) { g.defer_table_bind = true; }
            ~Defer() { g.defer_table_bind = prev; }
        } defer;
        if (drops_have_rules()) drops_apply_rules(table);  // the old packs' drop rules (registry rebind deferred until after nc_drops_table)
        nc_drops_table(table);                             // new items' stacks; a repointed table gets the rules again (registry rebind deferred)
    }
    registry_live_table(table);                        // bind the registry's layers ONCE over the stacks the game reads now
}

std::optional<registry::Result> registry_live_result() {
    std::shared_ptr<const registry::Result> snap;
    {
        std::lock_guard lock(store_mutex());
        if (!g.have_report || !g.reported) return std::nullopt;
        snap = g.reported;
    }
    return *snap;  // a copy made outside store_mutex: the next application replaces the pointer, never mutates *snap
}

KilnResult registry_live_begin(KilnOwner owner, const std::string& mod, uint32_t point, uint64_t* out) {
    if (!owner || !out || point < 1 || point > 4) return KILN_ERR_INVALID_ARGUMENT;
    std::string why;
    if (!registry::mod_id_ok(mod, &why)) return KILN_ERR_INVALID_ARGUMENT;
    {
        std::lock_guard lock(store_mutex());
        if (retired(owner)) return KILN_ERR_REVOKED;
    }
    if (!ensure_live_base()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(store_mutex());
    if (retired(owner)) return KILN_ERR_REVOKED;
    if (!g.in || g.in->prepare) return KILN_ERR_UNAVAILABLE;
    // review2 S4: per-owner caps (16 open drafts, 256 retained changes) below the process-wide ones (64, 1,024), so one mod
    // cannot starve the others. UNAVAILABLE either way; kiln.log names the cap once per owner.
    size_t drafts = 0, own_drafts = 0, own_changes = 0;
    for (const auto& [h, c] : g.changes) {
        drafts += !c.order;
        if (c.owner == owner) (c.order ? own_changes : own_drafts) += 1;
    }
    const char* cap = drafts >= 64 ? "the process-wide 64 open drafts" : g.changes.size() >= 1024 ? "the process-wide 1,024 retained changes"
                    : own_drafts >= 16 ? "its 16 open drafts" : own_changes >= 256 ? "its 256 retained changes" : nullptr;
    if (cap) {
        static std::set<std::pair<KilnOwner, std::string>> warned;  // under store_mutex
        if (warned.insert({owner, cap}).second) LOGW("registry (live): %s: begin refused (UNAVAILABLE): %s are in use", mod.c_str(), cap);
        return KILN_ERR_UNAVAILABLE;
    }
    LiveState::Change change;
    // A MOD_LOAD draft is no world's: begun in a world, it may still commit after that world ended (review4 nit).
    change.owner = owner; change.mod = mod; change.point = point; change.world = point == KILN_REGISTRY_LIVE_MOD_LOAD ? 0 : g.world;
    *out = ++g_next_change;
    g.changes.emplace(*out, std::move(change));
    return KILN_OK;
}

namespace {
// What a submission needs of the installed back-end and its draft, copied under store_mutex: the IR is parsed and checked
// outside the lock (dev.32: a full randomLoot call of 12,752 edits held the store's lock for 40 to 75 ms, which the world's
// tick and the game's drop-table loads wait for; Registry.Reauthor's pass submits off the world thread).
struct SubmitContext {
    std::shared_ptr<RegistryLive> in;  // its schema, regmap, rollback plan, decoded fields and check are fixed once installed
    std::string mod;
    uint32_t point = 0;
    uint64_t handle = 0;
    size_t index = 0;  // the batch's place in its change ("live:<handle>:<point>:<index>:<source>")
    std::map<std::string, size_t> prior;  // the change's earlier edits by registry (refuse_over_cap: each registry's own cap)
    bool per_entry = true;
};
struct Submission {
    registry::Batch batch;
    std::vector<registry::Refusal> refused, over;
    bool entry_restart = false, restart = false;
    KilnResult rc = KILN_OK;
    std::string error;  // INVALID_ARGUMENT's report text
};
// live fog (fog_live.h): a plain edit of a game:fog field goes to the render route instead of the start's boot
// back-end when the route carries the field on this process and build (reason left empty). When it does not, a resource field
// is read at game start as before (Restart, with why the route is off) and a height field is refused: no start writes it.
// None: not game:fog, or no route installed (host tests).
enum class FogRoute { None, Carried, Restart, Refused };
// Only the ineffective boot writer is replaced by the renderer proof. Missing/edited regmaps still refuse.
bool fog_height_record(const rmap::RegMap& rm, const std::string& field) {
    if (rm.side != "client" || !rm.verified() || rm.common_digest.empty() || rm.build.side != rm.side ||
        rm.exe_sha256.empty() || rm.build.exe_sha256 != rm.exe_sha256) return false;
    const auto b = rm.build.rows.find("fog." + field);
    if (b == rm.build.rows.end() || (b->second != rmap::BuildRow::Ok && b->second != rmap::BuildRow::Unproven)) return false;
    const auto reg = rm.registries.find("fog");
    if (reg == rm.registries.end()) return false;
    const auto row = reg->second.rows.find(field);
    return row != reg->second.rows.end() &&
           (row->second.state == rmap::RowState::Mapped || row->second.state == rmap::RowState::Unproven);
}
FogRoute fog_route(const registry::Edit& edit, const FieldSpec* field, const registry::map::RegMap* rm, std::string* reason) {
    if (!g_fog_live || edit.registry != "fog" || !field || edit.element.on) return FogRoute::None;
    const std::string off = g_fog_live->refusal(field->name, rm);
    if (off.empty()) {
        if (fog_height_field(field->name) && (!rm || !fog_height_record(*rm, field->name))) {
            *reason = "fog." + field->name + ": regmap record does not match this client executable";
            return FogRoute::Refused;
        }
        return FogRoute::Carried;
    }
    if (!fog_height_field(field->name) && !fog_render_field(field->name)) {
        *reason = "RestartRequired: fog." + field->name + " is read at game start (live fog is off here: " + off + ")";
        return FogRoute::Restart;
    }
    *reason = "fog." + field->name + ": live fog is off here: " + off +
              (field->name.starts_with("height.") ? ". Height fog needs a fresh weather sample each frame"
                                                  : ". This fog field requires live fog on a qualified client");
    return FogRoute::Refused;
}
bool fog_height_routed(const registry::Edit& edit, const RegistryLive& in) {
    // Called only on the plain edits already admitted by fog_route. Do not repeat a mutable activation decision.
    return g_fog_live && edit.registry == "fog" && fog_height_field(edit.field) && !edit.element.on &&
           in.regmap && fog_height_record(*in.regmap, edit.field);
}

Submission parse_submission(const SubmitContext& c, const std::string& ir) {
    Submission s;
    const RegistryLive& in = *c.in;
    std::string why;
    auto document = registry::json::parse(ir, nullptr, false, true);
    if (document.is_object() && document.contains("edits") && document["edits"].is_array()) {
        auto& edits = document["edits"].get_ref<registry::json::array_t&>();
        uint32_t ordinal = 0;
        for (auto& edit : edits) {
            if (edit.is_object() && !edit.contains("n")) edit["n"] = ordinal;
            ++ordinal;
        }
        std::erase_if(edits, [&](const auto& edit) {
            if (!edit.is_object() || !edit.contains("entry") || !edit["entry"].is_string()) return false;
            const auto operation = edit["entry"].template get<std::string>();
            if (operation != "add" && operation != "remove") return false;
            registry::Refusal row; row.mod = c.mod;
            row.registry = edit.contains("registry") && edit["registry"].is_string() ? edit["registry"].template get<std::string>() : "";
            row.n = edit.contains("n") && edit["n"].is_number_unsigned() && edit["n"].template get<uint64_t>() <= UINT32_MAX ? edit["n"].template get<uint32_t>() : 0;
            row.id = operation == "add" && edit.contains("id") && edit["id"].is_string() ? edit["id"].template get<std::string>() : "";
            if (operation == "add" && !row.id.empty()) row.entry = row.registry + "|" + row.id;
            row.reason = "RestartRequired: " + row.registry + " entry " + operation + " is GameStart-only; restart the game to change entries";
            s.refused.push_back(std::move(row)); s.entry_restart = true;
            return true;
        });
    }
    std::vector<registry::Refusal> parsed_refusals;
    if (!registry::parse_batch(document, *in.schema, &s.batch, &parsed_refusals, &why)) {
        s.error = registry::json{{"error", why}}.dump();
        s.rc = KILN_ERR_INVALID_ARGUMENT;
        return s;
    }
    s.refused.insert(s.refused.end(), std::make_move_iterator(parsed_refusals.begin()), std::make_move_iterator(parsed_refusals.end()));
    if (s.batch.mod != c.mod) { s.rc = KILN_ERR_INVALID_ARGUMENT; return s; }
    registry::Batch& batch = s.batch;
    batch.source = "live:" + std::to_string(c.handle) + ":" + std::to_string(c.point) + ":" + std::to_string(c.index) + ":" + batch.source;
    // each registry's edits in the change against its own cap (schema editsPerCall): a batch over one is refused whole, with a
    // row per registry it names, and nothing of it is kept (owner 2026-11-26; before: one 4096 cap per change, INVALID_ARGUMENT)
    if (auto over = registry::refuse_over_cap(batch, s.refused, *in.schema, c.prior); !over.empty()) {
        for (auto& row : over) row.source = batch.source;
        s.over = std::move(over);
        return s;
    }
    for (auto& row : s.refused) row.source = batch.source;
    // review: what the schemas' id migrations renamed in a live change (the stage's registry.json "migrated" lists a start's)
    for (const std::string& note : batch.migrated) LOGI("registry (live): migrated %s %s %s", c.mod.c_str(), batch.source.c_str(), note.c_str());
    const bool left_out = !in.rollback.empty() && std::find(in.left_out.begin(), in.left_out.end(), c.mod) != in.left_out.end();
    std::erase_if(batch.edits, [&](const registry::Edit& edit) {
        std::string reason;
        const auto* reg = in.schema->registry(edit.registry);
        const auto* field = reg ? reg->field(edit.element.on ? edit.element.list : edit.field) : nullptr;
        // Availability precedes live timing: a personal edit is no work for the server, even when it needs a client restart.
        const std::string path = edit.element.on ? (edit.element.leaf.empty() ? edit.element.list : edit.element.list + "[]." + edit.element.leaf) : edit.field;
        const auto* owned = edit.element.on && !edit.element.leaf.empty() && reg ? reg->field(path) : field;
        if (in.regmap && in.regmap->side == "server") {
            const auto source = in.regmap->registries.find(edit.registry);
            if ((owned && owned->side == "client") || (source != in.regmap->registries.end() && source->second.entries.side == "client")) {
                s.refused.push_back({c.mod, batch.source, batch.stage, edit.n, registry::CLIENT_ONLY_SKIP_REASON, "", edit.registry, edit.select.id, path});
                return true;
            }
        }
        if (registry::declared::is_declared_name(edit.registry)) {
            // G13 (review-gate-g13 R10): Kiln holds a declared registry's values; this back-end binds none of it (it was taken here
            // and refused as a restart: "the base did not read ... at start")
            reason = edit.registry + " is a declared registry (Kiln holds its values): its live changes go through kiln.registry.declared "
                     "change (C#: Registries.ChangeDeclared)";
        } else if (left_out) {
            // review: a mod the rolled-back plan leaves out has none of its registry edits applied, live ones neither
            s.restart = true;
            reason = "RestartRequired: this start runs on the rolled-back registry plan " + in.rollback.substr(0, 12) + ", which leaves mod " + c.mod +
                     " out (registry.json rollback.leftOut); its registry edits apply after kilnctl registry rollback --clear and a restart";
        } else if (edit.entry != registry::EntryOp::None || !edit.raw.empty()) reason = "live changes use mapped Kiln fields, not entry add/remove or raw game paths";
        else if (!edit.texts.empty() && !(edit.game_texts && edit.registry == "lore")) {
            // 32.37 lane G: an added entry's name and description are its definition's, made once per start
            // (a lore note's texts answer the game's text lookup, so those change while the game runs: sync_live_lore_texts)
            s.restart = true;
            reason = "RestartRequired: " + edit.registry + " names and descriptions are given at GameStart (the added entry's definition carries them); restart the game to change them";
        }
        else if (edit.game_texts && in.text_support && in.regmap && in.regmap->side == "client" &&
                 in.text_support(edit.registry, &reason) != KILN_CAP_REASON_NONE)
            reason = edit.registry + " texts: " + reason;
        else if (const FogRoute route = fog_route(edit, field, in.regmap.get(), &reason); route != FogRoute::None) {
            if (route == FogRoute::Restart) s.restart = true;  // live fog: carried (reason empty) or refused with why
        }
        else if (field && field->applies == registry::Applies::Restart) { s.restart = true; reason = "RestartRequired: " + edit.registry + "." + field->name + " is read at game start"; }
        else if (field && !in.decoded.count(edit.registry + "." + field->name)) { s.restart = true; reason = "RestartRequired: the base did not read " + edit.registry + "." + field->name + " at start"; }
        if (reason.empty()) return false;
        // the place too: the reload reply, kilnctl status and the launcher name the field that waits
        s.refused.push_back({c.mod, batch.source, batch.stage, edit.n, reason, "", edit.registry, edit.select.id,
                             field ? field->name : std::string(), !edit.raw.empty()});
        return true;
    });
    for (auto& edit : batch.edits) edit.per_entry = c.per_entry;  // review4 NS6: entry points refuse per entry
    // render.fog_height replaces the boot proof only for the admitted pair. Check the runs between them in
    // place in submission order: a later selector may depend on any earlier edit, and n is a diagnostic id.
    auto guard = [&] {
        if (in.check) in.check(&batch, &s.refused);
        else registry::refuse_unmapped_edits(*in.regmap, *in.schema, &batch, &s.refused);
    };
    auto routed = [&](const auto& e) { return fog_height_routed(e, in); };
    if (std::none_of(batch.edits.begin(), batch.edits.end(), routed)) guard();
    else {
        std::vector<registry::Edit> kept;
        auto flush = [&] {
            if (batch.edits.empty()) return;
            guard();
            for (auto& e : batch.edits) kept.push_back(std::move(e));
            batch.edits.clear();
        };
        auto edits = std::exchange(batch.edits, {});
        kept.reserve(edits.size());
        for (auto& e : edits) {
            if (routed(e)) { flush(); kept.push_back(std::move(e)); }
            else batch.edits.push_back(std::move(e));
        }
        flush();
        batch.edits = std::move(kept);
    }
    const size_t skips = s.refused.size() - registry::refusal_count(s.refused);
    if (skips) LOGI("registry (live): %s: %zu edit(s) skipped (%s)", c.mod.c_str(), skips, registry::CLIENT_ONLY_SKIP_REASON);
    return s;
}
}  // namespace

KilnResult registry_live_submit(KilnOwner owner, uint64_t handle, const std::string& ir, RegistryLiveReply* out, std::string* report_text) {
    SubmitContext c;
    auto open = [&](LiveState::Change** change) -> KilnResult {
        const KilnResult rc = change_of(owner, handle, change);
        if (rc != KILN_OK) return rc;
        if ((*change)->order) return KILN_ERR_UNAVAILABLE;
        size_t bytes = 0;
        for (const auto& [h, other] : g.changes) bytes += other.bytes;
        if (ir.size() > 16u * 1024 * 1024 || bytes + ir.size() > 64u * 1024 * 1024) return KILN_ERR_INVALID_ARGUMENT;
        return KILN_OK;
    };
    {
        std::lock_guard lock(store_mutex());
        LiveState::Change* change = nullptr;
        if (const KilnResult rc = open(&change); rc != KILN_OK) return rc;
        for (const auto& b : change->batches)
            for (const auto& e : b.edits) ++c.prior[e.registry];
        for (const auto& r : change->refused) ++c.prior[r.registry];
        c.in = g.in, c.mod = change->mod, c.point = change->point, c.handle = handle, c.index = change->batches.size();
        c.per_entry = per_entry(*change);
    }
    Submission s = parse_submission(c, ir);
    std::lock_guard lock(store_mutex());
    LiveState::Change* change = nullptr;
    if (const KilnResult rc = open(&change); rc != KILN_OK) return rc;
    // another submit of the same draft landed meanwhile: this one's place in the change and its cap count are stale
    if (g.in != c.in || change->batches.size() != c.index) return KILN_ERR_UNAVAILABLE;
    if (change->fog_expired && std::any_of(s.batch.edits.begin(), s.batch.edits.end(),
                                          [](const auto& e) { return e.registry == "fog"; })) return KILN_ERR_UNAVAILABLE;
    if (s.rc != KILN_OK) {
        if (report_text && !s.error.empty()) *report_text = s.error;
        return s.rc;
    }
    if (!s.over.empty()) {
        LOGW("registry (live): %s: %s", change->mod.c_str(), s.over.front().reason.c_str());
        if (out) { *out = {}; out->accepted = 0; out->refused = static_cast<uint32_t>(s.over.size()); out->world = g.world; out->reason = s.over.front().reason; }
        if (report_text) {
            registry::json rows = registry::json::array();
            for (const auto& r : s.over) rows.push_back({{"n", r.n}, {"reason", r.reason}});
            *report_text = registry::json{{"accepted", 0}, {"refused", rows}}.dump();
        }
        change->refused.insert(change->refused.end(), s.over.begin(), s.over.end());
        return KILN_OK;
    }
    if (s.entry_restart) change->restart = change->entry_restart = true;
    if (s.restart) change->restart = true;
    const size_t errors = registry::refusal_count(s.refused);
    if (out) {
        *out = {}; out->accepted = static_cast<uint32_t>(s.batch.edits.size()); out->refused = static_cast<uint32_t>(errors);
        out->world = g.world;  // the ABI's skipped counter still means preserved foreign bytes, not informational no-ops
        // rel322: a submit's refusal names itself in the result too (the first one's reason, as a commit's result does); the commit
        // stays the verdict
        if (errors) {
            const auto first = std::find_if(s.refused.begin(), s.refused.end(), [](const auto& r) { return !registry::client_only_skip(r); });
            if (first != s.refused.end()) out->reason = first->reason;
        }
    }
    if (report_text) {
        registry::json report = {{"accepted", s.batch.edits.size()}, {"refused", registry::json::array()}};
        for (const auto& r : s.refused) {
            const char* key = registry::client_only_skip(r) ? "skipped" : "refused";
            if (!report.contains(key)) report[key] = registry::json::array();
            report[key].push_back({{"n", r.n}, {"reason", r.reason}});
        }
        *report_text = report.dump();
    }
    change->bytes += ir.size(); change->batches.push_back(std::move(s.batch));
    change->refused.insert(change->refused.end(), s.refused.begin(), s.refused.end());
    return KILN_OK;
}

namespace {
bool has_prefix(const registry::FieldOutcome& fo, const std::string& prefix) {
    return std::any_of(fo.chain.begin(), fo.chain.end(), [&](const ChainRow& row) {
        return registry::is_live_registry_row(row) && row.source.starts_with(prefix);
    });
}
std::vector<uintptr_t> change_slots(uint64_t handle) {
    std::vector<uintptr_t> slots;
    const std::string source = "live:" + std::to_string(handle) + ":";
    for (const auto& [ref, fo] : g.in->result.fields) {
        if (!has_prefix(fo, source)) continue;
        if (const auto it = g.fields.find(ref); it != g.fields.end())
            for (const auto& slot : it->second.slots) slots.push_back(slot.addr);
    }
    return slots;
}
uint32_t foreign_slots(const std::vector<uintptr_t>& slots) {
    std::set<uintptr_t> seen;
    for (uintptr_t addr : slots) { Slot slot; if (store_slot_copy(addr, &slot) && slot.foreign) seen.insert(addr); }
    return static_cast<uint32_t>(seen.size());
}
}

namespace {
// review2 S2: the worldLoad fields a change writes ("items.maxStack"), at most three, then a count.
std::string world_load_fields(const LiveState::Change& change) {
    std::set<std::string> names;
    for (const auto& batch : change.batches)
        for (const auto& edit : batch.edits) {
            const auto* reg = g.in->schema->registry(edit.registry);
            const auto* field = reg ? reg->field(edit.element.on ? edit.element.list : edit.field) : nullptr;
            if (field && field->applies == registry::Applies::WorldLoad) names.insert(edit.registry + "." + field->name);
        }
    std::string out;
    size_t n = 0;
    for (const auto& name : names) {
        if (n == 3) return out + " and " + std::to_string(names.size() - 3) + " more";
        out += (n++ ? ", " : "") + name;
    }
    return out;
}
}  // namespace

namespace {
// A candidate of a turn as its composition admits it (registry_live_commit's rules): the composition's refusals of its edits
// leave those edits out (at an entry point, only the entries refused: review2 S3), and a candidate left with nothing is refused
// whole. A turn on the world thread and a turn prepared off it (registry_live_prepare) admit the same way.
struct Admit {
    uint64_t handle = 0;
    std::string mod, prefix, refusal;
    std::vector<registry::Batch>* batches = nullptr;
    std::vector<registry::Refusal>* refused = nullptr;
    RegistryLiveReply* reply = nullptr;
    bool entries = false, go = true;
    uint32_t entry_refusals = 0, newly_refused = 0;
    std::set<std::pair<std::string, uint32_t>> refused_edits, entry_edits;
};
// result(): the composition with the candidates in; recompose(): compose again. A candidate refused whole leaves (drop, before
// the last composition) and its row goes to *early.
void admit(std::vector<Admit*>& cs, size_t stage_refusals, const std::function<const registry::Result&()>& result, const std::function<void()>& recompose,
           const std::function<void(Admit&)>& drop, std::vector<registry::Refusal>* early) {
    bool again = false;
    for (Admit* c : cs) {
        std::vector<registry::Refusal> refused_rows;
        // Parse/mapping refusals were counted on submit and are not in accepted. Only composition refusals
        // can reduce the accepted edit count here (exclusive, dependency or selector failures).
        std::set<std::pair<std::string, uint32_t>> submitted;
        for (const auto& row : *c->refused) submitted.emplace(row.source, row.n);
        // compose_after appends to the stage result. GameStart labels can look exactly like a live handle.
        const auto& rows = result().refused;
        for (size_t i = stage_refusals; i < rows.size(); ++i) {
            const auto& row = rows[i];
            if (row.source.rfind(c->prefix, 0) == 0 && !submitted.count({row.source, row.n})) {
                refused_rows.push_back(row);
                if (c->refusal.empty()) c->refusal = row.reason;
            }
        }
        for (const auto& row : refused_rows) {
            if (c->entries && !row.id.empty()) {  // review2 S3: an entry point drops that selected entry alone
                for (auto& batch : *c->batches)
                    if (batch.source == row.source)
                        for (auto& edit : batch.edits)
                            if (edit.n == row.n) edit.select.except.insert(row.id);
                c->entry_edits.emplace(row.source, row.n);
                c->refused->push_back(row);
                ++c->entry_refusals;
            } else {
                c->refused_edits.emplace(row.source, row.n);
            }
        }
        c->newly_refused = static_cast<uint32_t>(c->refused_edits.size());
        if (c->newly_refused || c->entry_refusals) {
            for (auto& batch : *c->batches)
                std::erase_if(batch.edits, [&](const auto& edit) { return c->refused_edits.count({batch.source, edit.n}) != 0; });
            for (const auto& row : refused_rows)
                if (c->refused_edits.count({row.source, row.n})) c->refused->push_back(row);
            again = true;
        }
    }
    if (again) recompose(); // a refused edit cannot activate later just because another handle was reverted
    again = false;
    for (Admit* c : cs) {
        if (!c->entry_refusals) continue;  // an edit whose every selected entry was refused applies nowhere: refused as a whole
        std::set<std::pair<std::string, uint32_t>> present;
        for (const auto& [ref, fo] : result().fields)
            for (const auto& row : fo.chain)
                if (registry::is_live_registry_row(row) && row.source.starts_with(c->prefix)) present.emplace(row.source, row.n);
        uint32_t empty = 0;
        for (auto& batch : *c->batches)
            std::erase_if(batch.edits, [&](const auto& edit) {
                const bool gone = c->entry_edits.count({batch.source, edit.n}) && !present.count({batch.source, edit.n});
                empty += gone;
                return gone;
            });
        again |= empty != 0;
        c->newly_refused += empty;
    }
    if (again) recompose();
    again = false;
    for (Admit* c : cs) {
        RegistryLiveReply& reply = *c->reply;
        reply.refused += static_cast<uint32_t>(c->refused_edits.size()) + c->entry_refusals;
        reply.accepted -= std::min(reply.accepted, c->newly_refused);
        if (c->entries && reply.reason.empty()) reply.reason = c->refusal;  // a refusal of the submit came first
        if (reply.accepted) continue;
        drop(*c);
        c->go = false, again = true;
        reply.outcome = RegistryLiveOutcome::Refused; if (reply.reason.empty()) reply.reason = c->refusal;
        early->push_back({c->mod, c->prefix, registry::Stage::Alter, 0, c->refusal, ""});
    }
    if (again) recompose();
    std::erase_if(cs, [](const Admit* c) { return !c->go; });
}

// Managed callers see the commit reply. Keep the first fog refusal (any: of every registry) when other edits can still proceed.
std::string fog_refusal_or(const LiveState::Change& change, const char* fallback, bool any = false) {
    for (const auto& row : change.refused)
        if ((any || row.registry == "fog") && !registry::client_only_skip(row)) return row.reason;
    return fallback;
}
// A draft's first look as a turn takes it (registry_live_commit's): a change that cannot commit now (a restart, no edits, no
// world) gets its reply and true; its rows go to *early.
bool refused_before_turn(const LiveState::Change& change, bool world_now, RegistryLiveReply* reply, std::vector<registry::Refusal>* early,
                         bool* erase) {
    *erase = false;
    reply->world = g.world; reply->refused = static_cast<uint32_t>(registry::refusal_count(change.refused));
    for (const auto& b : change.batches) reply->accepted += static_cast<uint32_t>(b.edits.size());
    if (change.entry_restart && !change.refused.empty()) {
        const auto entry = std::find_if(change.refused.begin(), change.refused.end(), [](const auto& r) { return r.reason.starts_with("RestartRequired:"); });
        if (entry != change.refused.end()) reply->reason = entry->reason;
    }
    if (change.entry_restart && !per_entry(change)) {
        reply->outcome = RegistryLiveOutcome::RestartRequired; reply->accepted = 0;
        early->insert(early->end(), change.refused.begin(), change.refused.end());
        return *erase = true;
    }
    if (!reply->accepted) {
        const auto error = std::find_if(change.refused.begin(), change.refused.end(), [](const auto& r) { return !registry::client_only_skip(r); });
        if (!reply->refused && !change.refused.empty()) {
            // Only opposite-side edits: a successful zero-accepted no-op. Skipped remains reserved for foreign bytes.
            reply->outcome = RegistryLiveOutcome::Applied;
            reply->reason.clear();
        } else {
            reply->outcome = change.restart ? RegistryLiveOutcome::RestartRequired : RegistryLiveOutcome::Refused;
            reply->reason = error != change.refused.end() ? error->reason : "the transaction has no edits";
        }
        early->insert(early->end(), change.refused.begin(), change.refused.end());
        return *erase = true;
    }
    if ((change.world && change.world != g.world) || (!world_now && (change.point == 2 || change.point == 4))) {
        reply->outcome = RegistryLiveOutcome::WorldRequired; reply->reason = "a world is required, or the draft's world has ended";
        return true;
    }
    if (world_now && reply->refused && reply->reason.empty()) reply->reason = fog_refusal_or(change, "");
    return false;
}

// One turn of the live back-end, store_mutex held on the world thread: the candidates (drafts) commit in the order given, each
// later than the one before, and the replaced (retained changes) come out, in one composition and one write of what changes
// (dev.32, Registry.Reauthor: before, the new pass committed over the earlier layers and they were taken back after, two
// compositions and two writes of every bound slot). A commit is a turn of one candidate and nothing replaced. A candidate
// whose own write, binding or slot fails rolls the whole turn back: no candidate stays, and every replaced change is back in
// its place as it was (a re-authored pass that cannot land keeps the earlier layers). replies: one per candidate, then one
// per replaced change (Reverted; Refused with the reason when the turn rolled back and it stayed).
struct TurnItem {
    KilnOwner owner = 0;
    uint64_t handle = 0;
};
void fog_before_admission();
void turn(const std::vector<TurnItem>& commit, const std::vector<TurnItem>& replaced, std::vector<RegistryLiveReply>* replies) {
    replies->assign(commit.size() + replaced.size(), RegistryLiveReply{});
    struct Candidate {
        Admit admit;
        LiveState::Change* change = nullptr;
        uint32_t skipped = 0;
        std::vector<registry::Refusal> bound;  // its entries refused at binding (review4 NS6)
        bool nothing = false;
    };
    std::vector<registry::Refusal> early;  // rows of candidates refused whole before the turn wrote
    std::vector<Candidate> cs;
    cs.reserve(commit.size());
    for (size_t i = 0; i < commit.size(); ++i) {
        const uint64_t handle = commit[i].handle;
        LiveState::Change* change = &g.changes.at(handle);
        bool erase = false;
        if (refused_before_turn(*change, g.world != 0, &(*replies)[i], &early, &erase)) {
            if (erase) g.changes.erase(handle);
            continue;
        }
        Candidate c;
        c.change = change;
        c.admit.handle = handle, c.admit.mod = change->mod, c.admit.prefix = "live:" + std::to_string(handle) + ":";
        c.admit.batches = &change->batches, c.admit.refused = &change->refused, c.admit.reply = &(*replies)[i];
        c.admit.entries = per_entry(*change);
        cs.push_back(std::move(c));
    }
    // The replaced changes leave the composition before the candidates join it, so a candidate composes over what lies below
    // the earlier layers it takes the place of; their slots are kept for the replies (another writer's bytes left alone).
    std::vector<std::vector<uintptr_t>> replaced_slots;
    for (const TurnItem& r : replaced) {
        replaced_slots.push_back(change_slots(r.handle));
        g.changes.at(r.handle).aside = true;
    }
    auto take_out = [&](const ApplyOutcome* applied) {  // the turn holds: the replaced changes go
        for (size_t i = 0; i < replaced.size(); ++i) {
            RegistryLiveReply& reply = (*replies)[commit.size() + i];
            reply.world = g.world; reply.outcome = RegistryLiveOutcome::Reverted;
            g.changes.erase(replaced[i].handle);
            if (!applied) continue;
            reply.skipped = foreign_slots(replaced_slots[i]);
            if (!applied->error.empty()) reply.outcome = RegistryLiveOutcome::Unverified, reply.reason = applied->error;
            else if (reply.skipped) reply.outcome = RegistryLiveOutcome::Skipped, reply.reason = "another writer's bytes were left unchanged during revert";
        }
    };
    if (!cs.empty()) {
        for (Candidate& c : cs) c.change->world = c.change->point == 1 ? 0 : g.world, c.change->order = ++g.next_order;
        compose_changes();
        std::vector<Admit*> admits;
        for (Candidate& c : cs) admits.push_back(&c.admit);
        if (g_fog_live && std::any_of(cs.begin(), cs.end(), [](const Candidate& c) { return c.admit.entries; }))
            fog_before_admission();
        admit(admits, g.stage_result->refused.size(), [] () -> const registry::Result& { return g.in->result; }, [] { compose_changes(); },
              [](Admit& a) { g.changes.erase(a.handle); }, &early);
        std::erase_if(cs, [](const Candidate& c) { return !c.admit.go; });
    }
    if (cs.empty() || !g.world) {
        // A rejected Gate update is not a request to remove the owner's existing fog
        // layer. Admission can reject it before the normal binding rollback below.
        if (cs.empty() && commit.size() == 1 && replaced.size() == 1 && fog_gate_layer(replaced.front().handle)) {
            g.changes.at(replaced.front().handle).aside = false;
            compose_changes();
            RegistryLiveReply& kept = replies->back();
            kept.world = g.world, kept.outcome = RegistryLiveOutcome::Refused;
            kept.reason = "kept the previous fog layer because its replacement was refused";
            g.refused.insert(g.refused.end(), early.begin(), early.end());
            queue_change_report();
            return;
        }
        for (Candidate& c : cs) {
            c.admit.reply->outcome = RegistryLiveOutcome::PendingWorld;
            c.admit.reply->reason = fog_refusal_or(*c.change, "the copied change will apply when a world loads");
        }
        if (replaced.empty()) {
            g.refused.insert(g.refused.end(), early.begin(), early.end());
            queue_change_report();
            return;
        }
        take_out(nullptr);
        if (g.world) {
            const ApplyOutcome reverted = apply_changes({}, false, false, false, &early);
            for (size_t i = 0; i < replaced.size(); ++i) {
                RegistryLiveReply& reply = (*replies)[commit.size() + i];
                reply.skipped = foreign_slots(replaced_slots[i]);
                if (!reverted.error.empty()) reply.outcome = RegistryLiveOutcome::Unverified, reply.reason = reverted.error;
                else if (reply.skipped) reply.outcome = RegistryLiveOutcome::Skipped, reply.reason = "another writer's bytes were left unchanged during revert";
            }
        } else {
            g.refused.insert(g.refused.end(), early.begin(), early.end());
            compose_changes();
            queue_change_report();
        }
        return;
    }
    std::set<uint64_t> live;
    for (const Candidate& c : cs) live.insert(c.admit.handle);
    const ApplyOutcome applied = apply_changes(live, false, false, true, &early);
    const Candidate* failed = nullptr;
    for (Candidate& c : cs) {
        RegistryLiveReply& reply = *c.admit.reply;
        reply.skipped = foreign_slots(change_slots(c.admit.handle));
        // review4 NS6: an entry point's entries refused at binding (an inexact whole-number cost, ...) are left out
        // alone and counted; the rest applies. Nothing left at all: refused like a whole transaction.
        if (const auto it = applied.entries.find(c.admit.handle); it != applied.entries.end()) c.bound = it->second;
        reply.refused += static_cast<uint32_t>(c.bound.size());
        if (!c.bound.empty() && reply.reason.empty()) reply.reason = c.bound.front().reason;
        const std::string& prefix = c.admit.prefix;
        c.nothing = !c.bound.empty() && std::none_of(g.in->result.fields.begin(), g.in->result.fields.end(), [&](const auto& kv) {
            return has_prefix(kv.second, prefix);
        });
        if (!failed && (c.admit.handle == applied.failed || reply.skipped || c.nothing)) failed = &c;
    }
    if (!applied.candidate.empty() || !applied.unbound.empty() || failed) {
        if (!failed) failed = &cs.front();
        const std::string own = failed->admit.handle == applied.failed ? (!applied.candidate.empty() ? applied.candidate : applied.unbound)
            : failed->nothing ? failed->bound.front().reason : "another writer owns a target slot";
        for (Candidate& c : cs) g.changes.erase(c.admit.handle);
        for (const TurnItem& r : replaced) g.changes.at(r.handle).aside = false;
        // The rollback keeps the rows the first pass found (other changes it rejected) and charges no failed write to a
        // retained change: this is the candidates' own failure (review4 NM1).
        const ApplyOutcome rollback = apply_changes(0, true, false, false);
        for (Candidate& c : cs) {
            RegistryLiveReply& reply = *c.admit.reply;
            const std::string why = &c == failed ? own : "its turn rolled back: live change " + std::to_string(failed->admit.handle) + ": " + own;
            reply.outcome = rollback.error.empty() ? (reply.skipped ? RegistryLiveOutcome::Skipped : RegistryLiveOutcome::Refused) : RegistryLiveOutcome::Unverified;
            reply.accepted = 0;
            if (!c.nothing) ++reply.refused;  // an empty candidate's refused entries were already counted above
            reply.reason = not_exact_reason(why) ? why : "the live transaction was not committed: " + why;
            if (!rollback.error.empty()) reply.reason += "; rollback unverified: " + rollback.error;
            g.refused.push_back({c.admit.mod, "live:" + std::to_string(c.admit.handle), registry::Stage::Alter, 0, reply.reason, ""});
        }
        for (size_t i = 0; i < replaced.size(); ++i) {
            RegistryLiveReply& reply = (*replies)[commit.size() + i];
            reply.world = g.world; reply.outcome = RegistryLiveOutcome::Refused;
            reply.reason = "kept: the turn that was to replace it was not committed (live change " + std::to_string(failed->admit.handle) + ": " + own + ")";
        }
        queue_change_report();
        return;
    }
    take_out(&applied);
    fog_written();
    if (!g.not_read_pending.empty() && g.in) {
        std::vector<const registry::Batch*> batches;
        for (const Candidate& c : cs)
            if (c.change && c.admit.reply && c.admit.reply->accepted)
                for (const registry::Batch& b : c.change->batches) batches.push_back(&b);
        log_not_read_ready(collect_not_read_hits(g.not_read_pending, batches, g.in->result));
    }
    for (Candidate& c : cs) {
        RegistryLiveReply& reply = *c.admit.reply;
        const std::string& prefix = c.admit.prefix;
        // pending only for this change's own fields: a drop table another change or a GameStart item removal's
        // disabled slots wait for leaves an unrelated change Applied (registry-proof, 31.x)
        const bool own_pending = std::any_of(g.pending_tables.fields.begin(), g.pending_tables.fields.end(), [&](const registry::FieldRef& field) {
            const auto it = g.in->result.fields.find(field);
            return it != g.in->result.fields.end() && has_prefix(it->second, prefix);
        });
        const bool fog = fog_pending(prefix);  // live fog: written when the renderer reads it, not now
        reply.outcome = own_pending || fog ? RegistryLiveOutcome::PendingResource : RegistryLiveOutcome::Applied;
        if (fog && reply.reason.empty()) reply.reason = fog_refusal_or(*c.change, kFogPending, /*any=*/true);
        // review2 S2: a worldLoad field is in place before a world's save is read. Written into a running world by
        // any point but WORLD_LOAD, it is applied now and named: its full effect starts at the next world load.
        if (c.change->point != KILN_REGISTRY_LIVE_WORLD_LOAD)
            if (const std::string late = world_load_fields(*c.change); !late.empty()) {
                const std::string note = late + " applies at world load: written now, in full effect from the next world load "
                                                "(this world's save was already read)";
                if (reply.reason.empty()) reply.reason = note;
                LOGI("registry (live): %s: live change %llu: %s", c.change->mod.c_str(), static_cast<unsigned long long>(c.admit.handle), note.c_str());
            }
    }
}
}  // namespace

KilnResult registry_live_commit(KilnOwner owner, uint64_t handle, RegistryLiveReply* out) {
    if (g_transaction_active) return KILN_ERR_UNAVAILABLE;
    TransactionScope transaction;
    std::vector<RegistryLiveReply> replies;
    {
        std::lock_guard lock(store_mutex());
        if (!on_live_thread()) return KILN_ERR_WRONG_THREAD;
        LiveState::Change* change = nullptr;
        const KilnResult rc = change_of(owner, handle, &change);
        if (rc != KILN_OK) return rc;
        if (change->order) return KILN_ERR_UNAVAILABLE;
        turn({{owner, handle}}, {}, &replies);
    }
    if (out) *out = replies.front();
    return KILN_OK;
}

KilnResult registry_live_replace(const RegistryLiveTurn& in, std::vector<RegistryLiveReply>* out) {
    if (g_transaction_active) return KILN_ERR_UNAVAILABLE;
    TransactionScope transaction;
    std::vector<RegistryLiveReply> replies;
    {
        std::lock_guard lock(store_mutex());
        if (!on_live_thread()) return KILN_ERR_WRONG_THREAD;
        std::set<uint64_t> seen;
        std::vector<TurnItem> commit, replaced;
        for (const auto& [owner, handle] : in.commit) {
            LiveState::Change* change = nullptr;
            const KilnResult rc = change_of(owner, handle, &change);
            if (rc != KILN_OK) return rc;
            if (change->order) return KILN_ERR_UNAVAILABLE;  // committed already: not a draft
            if (!seen.insert(handle).second) return KILN_ERR_INVALID_ARGUMENT;
            commit.push_back({owner, handle});
        }
        for (const auto& [owner, handle] : in.replaced) {
            LiveState::Change* change = nullptr;
            const KilnResult rc = change_of(owner, handle, &change);
            if (rc != KILN_OK) return rc;
            if (!change->order) return KILN_ERR_UNAVAILABLE;  // a draft: nothing of it is in place to replace
            if (!seen.insert(handle).second) return KILN_ERR_INVALID_ARGUMENT;
            replaced.push_back({owner, handle});
        }
        if (commit.empty() && replaced.empty()) return KILN_ERR_INVALID_ARGUMENT;
        turn(commit, replaced, &replies);
    }
    if (out) *out = std::move(replies);
    return KILN_OK;
}

namespace {
// ---- dev.32 LOOT-2: a turn prepared off the world thread (Registry.Reauthor's pass) ----
// The pass runs on a worker of Kiln.Host's. Its calls are parsed, composed, admitted, bound and evaluated there, from the live
// state as it is (registry_live_prepare: the store's lock held a slice at a time, so the world's tick and the game's loads
// take it in between); the world thread lands the result (registry_live_install_turn): the changes, bindings and refusal rows
// swap in, the registry's layers go on with their evaluations kept from the preparation, and one flush writes the bytes that
// change. The preparation is checked against the epochs when it lands: if the registry moved meanwhile it is not used. A turn
// the preparation does not cover (another change refusing anew, a removal, a formula, the stack guard) lands the classic way.
struct PlanChange {
    uint64_t handle = 0;
    KilnOwner owner = 0;
    std::string mod;
    uint32_t point = 0;
    std::vector<registry::Batch> batches;
    std::vector<registry::Refusal> refused;
    std::map<std::pair<std::string, uint32_t>, std::set<std::string>> world_except;
    std::vector<registry::Refusal> world_rows;
    uint64_t except_world = 0;
};
struct PlanCall : PlanChange {
    std::vector<registry::Batch> parsed;  // as submitted, before the composition left edits out (what the classic landing takes)
    std::vector<registry::Refusal> parsed_refused;
    bool restart = false, entry_restart = false, go = false, pending = false;
    size_t bytes = 0;
    RegistryLiveReply reply;
    Admit admit;
    std::vector<uintptr_t> slots;  // its fields' slots, once bound (a foreign one rolls the turn back, as registry_live_replace's)
};
struct Plan {
    uint64_t ticket = 0, epoch = 0, bind_epoch = 0, below = 0, world = 0;
    std::shared_ptr<RegistryLive> in;
    std::shared_ptr<const registry::Result> stage;
    std::shared_ptr<const registry::PreparedBase> prepared;
    std::vector<registry::EntryRef> removed;  // the composition's removals when prepared (live edits never change them)
    std::vector<PlanChange> others;           // the retained changes the turn keeps, in commit order (copies)
    std::vector<PlanCall> calls;
    std::vector<std::pair<KilnOwner, uint64_t>> replaced;
    std::vector<registry::Refusal> early;     // calls refused whole before the turn wrote
    registry::Result result;
    LiveState::Planning out;
    std::vector<uintptr_t> drop;         // slots the registry's layer leaves
    std::vector<uintptr_t> drop_band[2];  // slots the turn keeps one band of: their layer of the other band goes (the Gate)
    std::vector<PreparedLayer> layers;   // the layers it puts (put_all's), their evaluations kept, seq as put_all numbers them
    std::vector<std::string> not_read_fields;  // "<registry>.<field>" read-"never" fields newly hit by this turn (computed off-tick)
    std::string classic;                 // not empty: why this turn lands the classic way
};
std::map<uint64_t, std::shared_ptr<Plan>> g_plans;  // store_mutex
uint64_t g_next_ticket = 0;
constexpr size_t kPlanSlice = 512;  // fields or layers per hold of the store's lock while a turn is prepared or its report built
void (*g_plan_gap)() = nullptr;     // test-only: called before each slice of a preparation's binding, without taking the lock

// What a landed turn replaced (the old composition, bindings, changes): freed on a thread of its own, never on the world tick.
template <class T>
void free_later(T&& garbage) {
    try {
        std::thread([g = std::make_shared<std::decay_t<T>>(std::forward<T>(garbage))]() mutable { g.reset(); }).detach();
    } catch (const std::system_error&) {
        // no thread: freed here
    }
}

registry::Result plan_compose(const Plan& p) {
    registry::Result result = *p.stage;
    auto one = [&](const PlanChange& c) {
        registry::ModInput input;
        input.id = c.mod; input.batches = c.batches; input.refused = c.refused;
        input.generation = p.in->generations.count(c.mod) ? p.in->generations.at(c.mod) : 0;
        if (!c.world_except.empty() && c.except_world == p.world)
            for (auto& batch : input.batches)
                for (auto& edit : batch.edits)
                    if (const auto it = c.world_except.find({batch.source, edit.n}); it != c.world_except.end())
                        edit.select.except.insert(it->second.begin(), it->second.end());
        result = registry::compose_after(*p.in->schema, p.in->base, *p.prepared, result, {input});
        result.refused.insert(result.refused.end(), c.refused.begin(), c.refused.end());
    };
    for (const PlanChange& c : p.others) one(c);
    for (const PlanCall& c : p.calls)
        if (c.go) one(c);
    return result;
}
// store_mutex held: nothing the preparation read has moved since it began.
bool plan_current(const Plan& p) {
    return g.in == p.in && g.world == p.world && g.epoch == p.epoch && g.bind_epoch == p.bind_epoch && store_below_generation() == p.below;
}
struct PlanningScope {
    explicit PlanningScope(LiveState::Planning* out) { g.planning = out; }
    ~PlanningScope() { g.planning = nullptr; }
};
// admit permanently drops conflicting edits. First let the renderer reject unsupported height
// steps so their claims and values cannot suppress another author's valid edits. Keep the ordinary
// per-world refusal rows and rollback rules. Only the final composition can install a render link.
void fog_before_admission() {
    for (;;) {
        const auto fields = fog_fields(/*unsupported_only=*/true);
        if (fields.empty()) return;
        LiveState::Planning trial;
        {
            PlanningScope scope(&trial);
            fog_check(fields);
        }
        if (trial.refused.empty() || !exclude_refused_entries(trial.refused)) return;
        compose_changes();
    }
}
// Binds the plan's composition (prepare_bindings' put_all, into the plan) and evaluates every layer it puts over the value below
// the registry's band (its fold), the store's lock held a slice at a time. False: the live state moved meanwhile.
bool plan_bind(Plan& p) {
    p.out = LiveState::Planning{};
    std::vector<std::pair<const registry::FieldRef*, const registry::FieldOutcome*>> fields;
    fields.reserve(p.result.fields.size());
    for (const auto& [ref, fo] : p.result.fields) fields.emplace_back(&ref, &fo);
    for (size_t i = 0; i < fields.size(); i += kPlanSlice) {
        if (g_plan_gap) g_plan_gap();
        std::lock_guard lock(store_mutex());
        if (!plan_current(p)) return false;
        PlanningScope scope(&p.out);
        for (size_t j = i; j < std::min(fields.size(), i + kPlanSlice); ++j) bind(*fields[j].first, *fields[j].second);
    }
    for (size_t i = 0; i < p.out.puts.size(); i += kPlanSlice) {
        if (g_plan_gap) g_plan_gap();
        std::lock_guard lock(store_mutex());
        if (!plan_current(p)) return false;
        PlanningScope scope(&p.out);
        for (size_t j = i; j < std::min(p.out.puts.size(), i + kPlanSlice); ++j) {
            auto& put = p.out.puts[j];
            bool foreign = false;
            const bool input = put.band ? store_stack_input(put.addr, put.n, put.below.data(), &foreign)
                                        : store_registry_input(put.addr, put.n, put.below.data(), &foreign);
            if (!input || foreign) continue;  // not evaluated, as a fold leaves it
            std::string why;
            put.ok = (*put.eval)(put.below.data(), put.n, put.want.data(), &why);
        }
    }
    return true;
}
// review4 NS6 in the plan (exclude_refused_entries): a call's entries refused at binding or evaluation are left out for this
// world. True: one was newly left out (compose and bind again). Rows of a change the turn keeps, or rows without an entry, are
// the classic way's (it rejects or leaves out that change).
bool plan_exclude(Plan& p) {
    bool any = false;
    auto rows_of = [&](uint64_t handle) {
        const std::string prefix = "live:" + std::to_string(handle) + ":";
        std::vector<const registry::Refusal*> rows;
        for (const auto& r : p.out.refused)
            if (r.source.rfind(prefix, 0) == 0) rows.push_back(&r);
        return rows;
    };
    for (const PlanChange& o : p.others)
        if (!rows_of(o.handle).empty()) return p.classic = "a change the turn keeps refuses in this world now", false;
    for (PlanCall& c : p.calls) {
        if (!c.go) continue;
        const auto rows = rows_of(c.handle);
        if (rows.empty()) continue;
        if (c.point == KILN_REGISTRY_LIVE_MANUAL || std::any_of(rows.begin(), rows.end(), [](const auto* r) { return r->id.empty(); }))
            return p.classic = "a call's refusal has no entry of its own", false;
        if (c.except_world != p.world) c.world_except.clear(), c.world_rows.clear(), c.except_world = p.world;
        for (const auto* r : rows)
            if (c.world_except[{r->source, r->n}].insert(r->id).second) {
                c.world_rows.push_back(*r);
                any = true;
            }
    }
    return any;
}
void plan_keep_row(std::vector<registry::Refusal>* rows, const registry::Refusal& r) {  // keep_row's rule
    const bool seen = std::any_of(rows->begin(), rows->end(), [&](const registry::Refusal& x) {
        return x.mod == r.mod && x.source == r.source && x.n == r.n && x.reason == r.reason;
    });
    if (!seen) rows->push_back(r);
}
LiveState::Change change_of_call(PlanCall& c, bool admitted, uint64_t world) {
    LiveState::Change ch;
    ch.owner = c.owner, ch.mod = c.mod, ch.point = c.point, ch.world = c.point == KILN_REGISTRY_LIVE_MOD_LOAD ? 0 : world;
    ch.bytes = c.bytes, ch.restart = c.restart, ch.entry_restart = c.entry_restart;
    if (admitted) {
        ch.batches = std::move(c.batches), ch.refused = std::move(c.refused);
        ch.world_except = std::move(c.world_except), ch.world_rows = std::move(c.world_rows), ch.except_world = c.except_world;
    } else {
        ch.batches = std::move(c.parsed), ch.refused = std::move(c.parsed_refused);
    }
    return ch;
}
// The classic landing of a prepared turn: its calls as drafts, then registry_live_replace's turn on the world thread.
void land_classic(Plan& p, std::vector<RegistryLiveReply>* replies, std::vector<uint64_t>* handles) {
    std::vector<TurnItem> commit, replaced;
    for (PlanCall& c : p.calls) {
        g.changes.emplace(c.handle, change_of_call(c, false, g.world));
        commit.push_back({c.owner, c.handle});
    }
    for (const auto& [owner, handle] : p.replaced) replaced.push_back({owner, handle});
    turn(commit, replaced, replies);
    handles->assign(p.calls.size(), 0);
    for (size_t i = 0; i < p.calls.size(); ++i) {
        const auto it = g.changes.find(p.calls[i].handle);
        if (it == g.changes.end()) continue;
        if (it->second.order) (*handles)[i] = p.calls[i].handle;
        else g.changes.erase(it);  // a draft the turn could not commit (a world required): not left behind
    }
}
}  // namespace

uint64_t registry_live_epoch() {
    std::lock_guard lock(store_mutex());
    return g.epoch;
}

KilnResult registry_live_prepare(const std::vector<RegistryLiveCall>& calls, const std::vector<std::pair<KilnOwner, uint64_t>>& replaced,
                                 uint64_t epoch, uint64_t* ticket, uint32_t* stale) {
    if (!ticket || !stale) return KILN_ERR_INVALID_ARGUMENT;
    *ticket = 0, *stale = 0;
    if (calls.empty() && replaced.empty()) return KILN_ERR_INVALID_ARGUMENT;
    // If a lazy start has not prepared the full base yet and we are on the world thread (e.g. batched WorldLoad turn),
    // prepare the base outside store_mutex first, just like registry_live_begin().
    {
        bool need_base = false;
        std::shared_ptr<RegistryLive> pre_in;
        uint64_t pre_epoch = 0;
        {
            std::lock_guard lock(store_mutex());
            if (g.in && g.in->prepare && g.world && on_live_thread()) {
                if (epoch && epoch != g.epoch) return *stale = 1, KILN_ERR_UNAVAILABLE;
                need_base = true;
                pre_in = g.in;
                pre_epoch = g.epoch;
            }
        }
        if (need_base) {
            if (!ensure_live_base()) return KILN_ERR_UNAVAILABLE;
            std::lock_guard lock(store_mutex());
            if (g.in == pre_in && epoch && epoch == pre_epoch && g.epoch == pre_epoch + 1) epoch = g.epoch;
        }
    }
    // review of LOOT-2: on the world thread (Kiln.Host's turn after three stale ones: pass, preparation and landing in one step)
    // the preparation holds the store's lock throughout. The tick waits for it either way; held, nothing can move under it (a
    // drop table a job thread loads between two slices), so the turn it prepares lands. Off it, the slices let the tick in.
    std::unique_lock<StoreMutex> whole(store_mutex(), std::defer_lock);
    {
        std::lock_guard lock(store_mutex());
        if (g.world && on_live_thread()) whole.lock();
    }
    auto p = std::make_shared<Plan>();
    PendingNotRead pending_not_read;
    {
        std::lock_guard lock(store_mutex());
        if (!g.in || g.in->prepare || !g.world) return KILN_ERR_UNAVAILABLE;
        if (epoch && epoch != g.epoch) return *stale = 1, KILN_ERR_UNAVAILABLE;
        if (!g.not_read_pending.empty()) pending_not_read = g.not_read_pending;
        std::set<uint64_t> seen;
        for (const auto& [owner, handle] : replaced) {
            LiveState::Change* change = nullptr;
            if (const KilnResult rc = change_of(owner, handle, &change); rc != KILN_OK) return rc;
            if (!change->order || change->aside || !seen.insert(handle).second) return KILN_ERR_INVALID_ARGUMENT;
        }
        for (const RegistryLiveCall& call : calls) {
            std::string why;
            if (!call.owner || retired(call.owner)) return call.owner ? KILN_ERR_REVOKED : KILN_ERR_INVALID_ARGUMENT;
            if (call.point < 1 || call.point > 4 || !registry::mod_id_ok(call.mod, &why)) return KILN_ERR_INVALID_ARGUMENT;
        }
        // the live caps (registry_live_begin's): the calls' changes replace the replaced ones, checked per distinct owner
        if (g.changes.size() + calls.size() > 1024 + replaced.size()) return KILN_ERR_UNAVAILABLE;
        std::map<KilnOwner, size_t> add_by_owner, rep_by_owner;
        for (const RegistryLiveCall& call : calls) ++add_by_owner[call.owner];
        for (const auto& [owner, handle] : replaced) ++rep_by_owner[owner];
        for (const auto& [owner, add_n] : add_by_owner) {
            size_t own = 0;
            for (const auto& [h, c] : g.changes) own += c.order && c.owner == owner;
            if (own + add_n > 256 + rep_by_owner[owner]) return KILN_ERR_UNAVAILABLE;
        }
        p->in = g.in, p->stage = g.stage_result, p->prepared = g.prepared, p->world = g.world, p->removed = g.in->result.removed;
        p->epoch = g.epoch, p->bind_epoch = g.bind_epoch, p->below = store_below_generation();
        std::vector<const std::pair<const uint64_t, LiveState::Change>*> ordered;
        for (const auto& kv : g.changes)
            if (kv.second.order && !retired(kv.second.owner) && !inactive_now(kv.second) && !seen.count(kv.first)) ordered.push_back(&kv);
        std::sort(ordered.begin(), ordered.end(), [](const auto* a, const auto* b) { return a->second.order < b->second.order; });
        for (const auto* kv : ordered) {
            const LiveState::Change& c = kv->second;
            PlanChange o;
            o.handle = kv->first, o.owner = c.owner, o.mod = c.mod, o.point = c.point, o.batches = c.batches, o.refused = c.refused;
            o.world_except = c.world_except, o.world_rows = c.world_rows, o.except_world = c.except_world;
            p->others.push_back(std::move(o));
        }
        for (const RegistryLiveCall& call : calls) {
            PlanCall c;
            c.handle = ++g_next_change, c.owner = call.owner, c.mod = call.mod, c.point = call.point, c.bytes = call.ir.size();
            p->calls.push_back(std::move(c));
        }
        p->replaced = replaced;
        p->ticket = ++g_next_ticket;
    }
    // the base's composition index: the live state's, or built here outside the store's lock (the base does not change once its
    // first-use preparation is done, and this one waits for that) and kept for the live state when it has not moved meanwhile
    if (!p->prepared) {
        auto built = registry::prepare_base(p->in->base, p->stage.get());
        ++g_prepared_builds;
        std::lock_guard lock(store_mutex());
        if (g.in == p->in && g.stage_result == p->stage && !g.prepared) g.prepared = built;
        p->prepared = std::move(built);
    }
    // the calls, parsed and checked as kiln.registry.live submit takes them (outside the lock)
    for (size_t i = 0; i < calls.size(); ++i) {
        PlanCall& c = p->calls[i];
        if (calls[i].ir.size() > 16u * 1024 * 1024) return KILN_ERR_INVALID_ARGUMENT;
        SubmitContext sc;
        sc.in = p->in, sc.mod = c.mod, sc.point = c.point, sc.handle = c.handle, sc.index = 0, sc.per_entry = c.point != KILN_REGISTRY_LIVE_MANUAL;
        Submission sub = parse_submission(sc, calls[i].ir);
        if (sub.rc != KILN_OK) return sub.rc;
        if (!sub.over.empty()) {
            LOGW("registry (live): %s: %s", c.mod.c_str(), sub.over.front().reason.c_str());
            c.refused = std::move(sub.over);
        } else {
            c.restart = sub.entry_restart || sub.restart, c.entry_restart = sub.entry_restart;
            c.batches.push_back(std::move(sub.batch));
            c.refused = std::move(sub.refused);
        }
        c.parsed = c.batches, c.parsed_refused = c.refused;
        // registry_live_commit's first look
        LiveState::Change look;
        look.mod = c.mod, look.point = c.point, look.world = c.point == KILN_REGISTRY_LIVE_MOD_LOAD ? 0 : p->world;
        look.restart = c.restart, look.entry_restart = c.entry_restart;
        look.batches = std::move(c.batches), look.refused = std::move(c.refused);
        bool erase = false;
        std::vector<registry::Refusal> early;
        c.reply.world = p->world;
        {
            std::lock_guard lock(store_mutex());
            c.go = !refused_before_turn(look, true, &c.reply, &early, &erase);
        }
        c.batches = std::move(look.batches), c.refused = std::move(look.refused);
        if (!c.go && !erase) return *stale = 1, KILN_ERR_UNAVAILABLE;  // its world ended meanwhile
        p->early.insert(p->early.end(), early.begin(), early.end());
    }
    // composed, admitted, bound and evaluated; again while the binding leaves entries out (apply_changes' loop)
    for (PlanCall& c : p->calls) {
        c.admit = Admit{};
        c.admit.handle = c.handle, c.admit.mod = c.mod, c.admit.prefix = "live:" + std::to_string(c.handle) + ":";
        c.admit.batches = &c.batches, c.admit.refused = &c.refused, c.admit.reply = &c.reply;
        c.admit.entries = c.point != KILN_REGISTRY_LIVE_MANUAL, c.admit.go = c.go;
    }
    p->result = plan_compose(*p);
    {
        std::vector<Admit*> admits;
        for (PlanCall& c : p->calls)
            if (c.go) admits.push_back(&c.admit);
        admit(admits, p->stage->refused.size(), [&]() -> const registry::Result& { return p->result; }, [&] { p->result = plan_compose(*p); },
              [&](Admit& a) {
                  for (PlanCall& c : p->calls)
                      if (c.handle == a.handle) c.go = false;
              }, &p->early);
    }
    for (int round = 0;; ++round) {
        if (!plan_bind(*p)) {
            std::lock_guard lock(store_mutex());
            return *stale = g.in == p->in && g.world == p->world && g.epoch == p->epoch && store_below_generation() == p->below ? 2 : 1,
                   KILN_ERR_UNAVAILABLE;
        }
        if (!p->classic.empty() || round > 64 || !plan_exclude(*p)) break;
        p->result = plan_compose(*p);
    }
    // what only the classic way covers
    if (p->classic.empty() && p->result.removed != p->removed) p->classic = "the composition's removals changed";
    if (p->classic.empty() && p->out.guard) p->classic = "a write needs its save guard switched on first";
    if (p->classic.empty() && p->out.dependent) p->classic = "a field's evaluation reads other fields' values";
    if (p->classic.empty() && p->out.drop_appends) p->classic = "a drop table's appended stacks are made by kiln.content first";
    if (p->classic.empty())
        for (const auto& [ref, fo] : p->result.fields)
            if (ref.registry == "drops" && std::any_of(fo.chain.begin(), fo.chain.end(), [](const ChainRow& r) {
                    return r.kind == registry::WriterKind::Check && r.source.starts_with("removal:"); })) {
                p->classic = "a drop table holds an item removal's exclusion";
                break;
            }
    // each call's own result (apply_changes' and registry_live_replace's): entries left out at binding, nothing left at all,
    // a drop table its fields wait for; and the rows every report of this world keeps (apply_changes' tail)
    for (PlanCall& c : p->calls) {
        if (!c.go) continue;
        const std::string prefix = "live:" + std::to_string(c.handle) + ":";
        if (c.except_world == p->world && !c.world_rows.empty()) {
            c.reply.refused += static_cast<uint32_t>(c.world_rows.size());
            if (c.reply.reason.empty()) c.reply.reason = c.world_rows.front().reason;
            if (std::none_of(p->result.fields.begin(), p->result.fields.end(), [&](const auto& kv) { return has_prefix(kv.second, prefix); }))
                p->classic = "a call has nothing left in this world";
        }
        for (const auto& field : p->out.pending_tables.fields)
            if (const auto it = p->result.fields.find(field); it != p->result.fields.end() && has_prefix(it->second, prefix)) c.pending = true;
        for (const auto& [ref, field] : p->out.fields)
            if (const auto it = p->result.fields.find(ref); it != p->result.fields.end() && has_prefix(it->second, prefix))
                for (const LiveSlot& slot : field.slots) c.slots.push_back(slot.addr);
        std::sort(c.slots.begin(), c.slots.end());
        if (c.point != KILN_REGISTRY_LIVE_WORLD_LOAD) p->classic = "a call of another point than WorldLoad";  // its world-load note
    }
    if (!pending_not_read.empty()) {
        std::vector<const registry::Batch*> batches;
        for (const PlanCall& c : p->calls)
            if (c.go && c.reply.accepted)
                for (const registry::Batch& b : c.batches) batches.push_back(&b);
        p->not_read_fields = collect_not_read_hits(pending_not_read, batches, p->result);
    }
    for (const auto& r : p->early) plan_keep_row(&p->out.refused, r);
    {
        std::vector<const PlanChange*> kept;  // in handle order, as apply_changes walks the live changes
        for (const PlanChange& o : p->others) kept.push_back(&o);
        for (const PlanCall& c : p->calls)
            if (c.go) kept.push_back(&c);
        std::sort(kept.begin(), kept.end(), [](const PlanChange* a, const PlanChange* b) { return a->handle < b->handle; });
        for (const PlanChange* c : kept)
            if (c->except_world == p->world) for (const auto& r : c->world_rows) plan_keep_row(&p->out.refused, r);
    }
    // each layer's evaluation kept (a fold over the same value below gives the same bytes without evaluating again), and the
    // slots the registry's layer leaves
    std::set<uintptr_t> planned;
    std::map<uintptr_t, uint8_t> planned_bands;  // bit 0 the registry band, bit 1 the stack band
    uint32_t ordinal = 0;
    p->layers.reserve(p->out.puts.size());
    for (auto& put : p->out.puts) {
        planned.insert(put.addr);
        planned_bands[put.addr] |= put.band ? 2 : 1;
        if (put.ok)
            put.eval = std::make_shared<const LayerEval>([inner = put.eval, below = put.below, want = put.want, n = put.n](
                                                             const uint8_t* b, uint8_t m, uint8_t* out, std::string* why) {
                if (m == n && std::memcmp(b, below.data(), n) == 0) return std::memcpy(out, want.data(), n), true;
                return (*inner)(b, m, out, why);
            });
        PreparedLayer l;
        l.addr = put.addr, l.kind = put.kind, l.id = put.id, l.field = put.field, l.sub = put.sub, l.n = put.n;
        l.seq = band_seq(put.band, ++ordinal), l.eval = std::move(put.eval), l.source = std::move(put.source), l.mod = put.mod, l.gate = put.gate;
        p->layers.push_back(std::move(l));
    }
    p->out.puts.clear();
    {
        std::lock_guard lock(store_mutex());
        if (!plan_current(*p)) return *stale = g.in == p->in && g.world == p->world && g.epoch == p->epoch && store_below_generation() == p->below ? 2 : 1,
                                     KILN_ERR_UNAVAILABLE;
        for (const auto& [a, bands] : store_owner_bands(registry_owner())) {
            const auto pb = planned_bands.find(a);
            if (pb == planned_bands.end()) { p->drop.push_back(a); continue; }
            for (int band = 0; band < 2; ++band)  // a band the slot has and the turn does not put again
                if ((bands & (1u << band)) && !(pb->second & (1u << band))) p->drop_band[band].push_back(a);
        }
        g_plans[p->ticket] = p;
        // a bounded set: a worker that prepares and never lands leaves at most the newest 16
        while (g_plans.size() > 16) g_plans.erase(g_plans.begin());
        *ticket = p->ticket;
    }
    return KILN_OK;
}

KilnResult registry_live_install_turn(uint64_t ticket, uint32_t flags, std::vector<RegistryLiveReply>* replies, std::vector<uint64_t>* handles,
                                      uint32_t* stale) {
    if (!replies || !handles || !stale) return KILN_ERR_INVALID_ARGUMENT;
    *stale = 0;
    if (g_transaction_active) return KILN_ERR_UNAVAILABLE;
    TransactionScope transaction;
    std::shared_ptr<Plan> p;
    std::lock_guard lock(store_mutex());
    if (!on_live_thread()) return KILN_ERR_WRONG_THREAD;
    if (const auto it = g_plans.find(ticket); it != g_plans.end()) p = std::move(it->second), g_plans.erase(it);
    if (!p) return KILN_ERR_NOT_FOUND;
    bool keeps = true;  // every replaced change still retained, every call's owner still there
    for (const auto& [owner, handle] : p->replaced) {
        LiveState::Change* change = nullptr;
        keeps = keeps && change_of(owner, handle, &change) == KILN_OK && change->order && !change->aside;
    }
    for (const PlanCall& c : p->calls) keeps = keeps && !retired(c.owner);
    // a preparation not landed is freed off the tick too (a full one is as big as the composition)
    if (!keeps || g.in != p->in || g.world != p->world || g.epoch != p->epoch || store_below_generation() != p->below)
        return free_later(std::move(p)), *stale = 1, KILN_ERR_UNAVAILABLE;
    // review of LOOT-2: a drop table the preparation found unloaded that the game has loaded since. With no live field waiting
    // for it (the pass is the first to edit it) its load moved no epoch, and the plan would leave its fields waiting for a load
    // that has happened: never written in this world. Stale in the bindings, as a load of a table the live state waits for is.
    const bool table_loaded = std::any_of(p->out.pending_tables.by_guid.begin(), p->out.pending_tables.by_guid.end(),
                                          [](const auto& kv) { return reg(KILN_CONTENT_DROPS).lookup(kv.first) != nullptr; });
    // live fog: the renderer's snapshot (and its link) is made on the world thread by apply_changes; a turn whose
    // composition holds a fog row of a live point, or that replaces one, lands the classic way
    if (p->classic.empty() && (fog_live_rows(p->result) || fog_live_rows(g.in->result))) p->classic = "game:fog's live fog is handed over by the classic way";
    const bool lore_turn = std::any_of(p->calls.begin(), p->calls.end(), [](const PlanCall& c) { return has_lore_texts(c.batches); }) ||
                           std::any_of(p->replaced.begin(), p->replaced.end(), [](const auto& r) {
                               const auto it = g.changes.find(r.second);
                               return it != g.changes.end() && has_lore_texts(it->second.batches);
                           });
    if (p->classic.empty() && lore_turn) p->classic = "lore note texts are handed over by the classic way";
    if (g.bind_epoch != p->bind_epoch || table_loaded || !p->classic.empty()) {
        // stale only in its bindings: prepared again unless asked; a turn the preparation does not cover lands the classic way
        if (p->classic.empty() && !(flags & kRegistryInstallAnyway)) return free_later(std::move(p)), *stale = 2, KILN_ERR_UNAVAILABLE;
        if (!p->classic.empty()) LOGI("registry (live): a prepared turn lands the classic way: %s", p->classic.c_str());
        land_classic(*p, replies, handles);
        free_later(std::move(p));
        return KILN_OK;
    }
    replies->assign(p->calls.size() + p->replaced.size(), RegistryLiveReply{});
    handles->assign(p->calls.size(), 0);
    // the changes: the calls in, in commit order, the replaced out (kept aside until the write is verified)
    for (size_t i = 0; i < p->calls.size(); ++i) {
        PlanCall& c = p->calls[i];
        (*replies)[i] = c.reply;
        if (!c.go) continue;
        LiveState::Change ch = change_of_call(c, true, g.world);
        ch.order = ++g.next_order;
        g.changes.emplace(c.handle, std::move(ch));
    }
    std::vector<std::pair<uint64_t, LiveState::Change>> was;
    for (const auto& [owner, handle] : p->replaced) {
        auto node = g.changes.extract(handle);
        was.emplace_back(handle, std::move(node.mapped()));
    }
    // the composition, bindings and rows the plan made, in (the live ones it replaces out, freed off the tick)
    std::swap(g.in->result, p->result);
    std::swap(g.fields, p->out.fields);
    std::swap(g.pending_tables, p->out.pending_tables);
    std::swap(g.table_fields, p->out.table_fields);
    std::swap(g.table_addrs, p->out.table_addrs);
    std::swap(g.refused, p->out.refused);
    std::swap(g.refused_keys, p->out.refused_keys);
    ++g.epoch, ++g.bind_epoch;
    // the registry's layers: off the slots it leaves, on where the plan bound them (put_all's), then one flush
    const KilnOwner owner = registry_owner();
    std::vector<std::shared_ptr<const LayerEval>> released;  // the replaced layers' evaluations: freed off the tick with the rest
    store_drop_many(owner, p->drop, &released);
    for (int band = 0; band < 2; ++band)
        if (!p->drop_band[band].empty()) store_drop_band_many(owner, p->drop_band[band], band == 1, &released);
    store_put_prepared_many(owner, p->layers, &released);
    g.ordinal = static_cast<uint32_t>(p->layers.size());
    const size_t skipped_before = store_skipped_count();
    std::vector<uintptr_t> missed;
    std::string ignored;
    store_flush_checked(&ignored, &missed);
    // review-int: kiln.gamedata is told after this flush as after apply_changes' (its events lists sorted again, the buff
    // mirror following the game's records): a re-authored pass may move an ability's moment or change a buff
    gd_section_written();
    tool_wear_written();  // G11b: items.toolWear's cells to kiln.items, as after apply_changes' flush
    base_stock_written();  // storage.craftingStock's cells must reach kiln-items on prepared turns too
    action_speed_written();  // attr-gear: items.attackSpeed's cells, as above
    visibility_range_written();  // dev.33.37: creatures.visibilityRange's cells, as above
    catch_count_written();       // 1.0: fishing.catchCountFactor's cells, as above
    mod_bonus_written();     // lane modattr-equip: mod attribute bonuses on items, as above
    const auto foreign = store_skipped_since(skipped_before);
    bool own = false;  // a call's own slot not written, or another writer's (registry_live_replace rolls such a turn back)
    for (const PlanCall& c : p->calls)
        for (uintptr_t a : foreign)
            own = own || std::binary_search(c.slots.begin(), c.slots.end(), a);
    if (!missed.empty() || own) {
        // the classic way sorts it out: the calls out, the replaced back, and the same turn composed and written again on the
        // world thread (its rollback, its replies, the failed writes charged as a commit charges them)
        for (const PlanCall& c : p->calls) g.changes.erase(c.handle);
        for (auto& [handle, change] : was) g.changes.emplace(handle, std::move(change));
        LOGI("registry (live): a prepared turn did not write whole (%zu writes failed, %zu slots another writer's): it lands the classic way",
             missed.size(), foreign.size());
        land_classic(*p, replies, handles);
        free_later(std::make_pair(std::move(p), std::move(released)));
        return KILN_OK;
    }
    for (size_t i = 0; i < p->calls.size(); ++i) {
        const PlanCall& c = p->calls[i];
        if (!c.go) continue;
        (*replies)[i].outcome = c.pending ? RegistryLiveOutcome::PendingResource : RegistryLiveOutcome::Applied;
        (*handles)[i] = c.handle;
    }
    for (size_t i = 0; i < p->replaced.size(); ++i) {
        RegistryLiveReply& reply = (*replies)[p->calls.size() + i];
        reply.world = g.world, reply.outcome = RegistryLiveOutcome::Reverted;
        if (foreign.empty()) continue;
        uint32_t skipped = 0;  // its slots another writer took meanwhile (the earlier bindings, now in the plan)
        const std::string prefix = "live:" + std::to_string(p->replaced[i].second) + ":";
        for (const auto& [ref, fo] : p->result.fields)
            if (has_prefix(fo, prefix))
                if (const auto f = p->out.fields.find(ref); f != p->out.fields.end())
                    for (const LiveSlot& slot : f->second.slots) skipped += std::find(foreign.begin(), foreign.end(), slot.addr) != foreign.end();
        if (skipped) reply.skipped = skipped, reply.outcome = RegistryLiveOutcome::Skipped, reply.reason = "another writer's bytes were left unchanged during revert";
    }
    // registry.json: built off the world thread (registry_live_build_report), or by the tick's publish after kReportOwedMs
    if (!p->not_read_fields.empty() && !g.not_read_pending.empty()) log_not_read_ready(p->not_read_fields);
    g.report_owed = true, g.report_owed_at = g_registry_now_ms();
    free_later(std::make_tuple(std::move(p), std::move(was), std::move(released)));
    return KILN_OK;
}

void registry_live_discard(uint64_t ticket) {
    std::shared_ptr<Plan> p;
    {
        std::lock_guard lock(store_mutex());
        if (const auto it = g_plans.find(ticket); it != g_plans.end()) p = std::move(it->second), g_plans.erase(it);
    }
    if (p) free_later(std::move(p));  // called on the tick: never freed there
}

bool registry_live_build_report() {
    if (content_held()) return false;  // never ahead of the load's own report, which waits for ready_now (the change's stays owed)
    return build_report_sliced(true, kTriggerReportOwed, 0, {});
}

KilnResult registry_live_revert(KilnOwner owner, uint64_t handle, RegistryLiveReply* out) {
    if (g_transaction_active) return KILN_ERR_UNAVAILABLE;
    TransactionScope transaction;
    RegistryLiveReply reply;
    {
        std::lock_guard lock(store_mutex());
        if (!on_live_thread()) return KILN_ERR_WRONG_THREAD;
        LiveState::Change* change = nullptr;
        const KilnResult rc = change_of(owner, handle, &change);
        if (rc != KILN_OK) return rc;
        const bool active = change->order != 0;
        const auto slots = change_slots(handle);
        g.changes.erase(handle);
        reply.world = g.world; reply.outcome = RegistryLiveOutcome::Reverted;
        if (active && g.world) {
            const ApplyOutcome reverted = apply_changes(0, false, false, false);
            reply.skipped = foreign_slots(slots);
            if (!reverted.error.empty()) { reply.outcome = RegistryLiveOutcome::Unverified; reply.reason = reverted.error; }
            else if (reply.skipped) { reply.outcome = RegistryLiveOutcome::Skipped; reply.reason = "another writer's bytes were left unchanged during revert"; }
        } else if (active) { compose_changes(); sync_live_lore_texts(); queue_change_report(); }
    }
    if (out) *out = reply;
    return KILN_OK;
}

void registry_live_owner_gone(KilnOwner owner) {
    if (!owner) return;
    std::lock_guard lock(g_retiring_mu); g_retiring.insert(owner);
}
void registry_live_world_begin(uint32_t kind, bool packs_follow) {
    // the drift probe's suspects, once per world: read outside the store's lock (the hook map is another service's)
    std::function<std::vector<std::string>()> suspects;
    {
        std::lock_guard lock(store_mutex());
        if (g.in) suspects = g.in->suspects;
    }
    // never call out under the store's lock (it is recursive: a caller holding it keeps the last world's suspects)
    const bool ask = suspects && !store_locked_here();
    std::vector<std::string> named = ask ? suspects() : std::vector<std::string>{};
    std::unique_lock lock(store_mutex());
    if (g.world) {
        fog_disarm();
        if (g_fog_session) fog_expire_world(false);
        std::erase_if(g.changes, [](const auto& row) {
            const auto& c = row.second;
            return c.order && c.fog_expired && c.batches.empty();
        });
    }
    g.world = ++g_next_world; g.world_kind = kind; ++g.epoch, ++g.bind_epoch;
    g.report_trigger_logged.clear();
    if (ask) g.suspects = std::move(named);
    // a partial base adopts at once, as ever: its adoption may read the whole base, which the packs' application would do under the lock
    g.adopt_due = packs_follow && g.in && !g.in->partial_base && !replays_stand_ins();
    if (!g.adopt_due) adopt_front_ends(&lock);
    put_stand_ins();  // J3c: a replayed package's values below every pack, before this world's packs apply
    if (g.in && (!g.entry_failures.empty() || !g.removal_failures.empty())) {
        g.entry_failures.clear(); g.removal_failures.clear(); rebuild_entry_stage();
    }
}
void registry_live_world_stop() {
    std::lock_guard lock(store_mutex());
    g.world = 0; g.world_kind = KILN_WORLD_KINDS; ++g.epoch, ++g.bind_epoch;
    g.adopt_due = false;
    tool_wear_world_stop();  // G11b: kiln.items forgets the ended world's items.toolWear values
    action_speed_world_stop();  // attr-gear: kiln.combat forgets the ended world's items.attackSpeed values
    visibility_range_world_stop();  // dev.33.37: kiln.world.relevance forgets the ended world's creatures.visibilityRange values
    catch_count_world_stop();       // 1.0: kiln.fishing forgets the ended world's fishing.catchCountFactor values
    mod_bonus_world_stop();     // lane modattr-equip: kiln.combat forgets the ended world's mod attribute bonuses
    base_stock_world_stop();  // cstock-live step 2: kiln-items' crafting stock overlay forgets the ended world's values
    std::erase_if(g.changes, [](const auto& item) { return item.second.world != 0; });
    g.fields.clear(); g.pending_tables.clear(); g.table_addrs.clear(); g.table_fields.clear();
    g.cfg_adds.clear(); g.row_adds.clear(); g.add_layered.clear(); g.row_lists.clear(); g.list_copies.clear(); g.row_cells.clear();
    g.standin_fields.clear(); g.standin_tables.clear(); g.standin_out.clear();  // J3c: the next world's begin puts them again
    g.drop_refresh.clear(); g.drop_appended.clear();  // G6b: kiln.content forgets the world's appended stacks too (drops_world_reset)
    g.link_removed.clear(); g.link_drops.clear(); g.link_layered.clear(); g.link_copies.clear();
    g.standin_partial.clear(); g.standin_kept_out.clear();
    g.bg_report_dirty = false; g.bg_report_immediate = false; g.bg_report_running = false;
    g.bg_report_first_at = 0; g.bg_report_last_at = 0; ++g.bg_report_token;
    g.bg_report_triggers = kTriggerNone; g.bg_report_tables = 0; g.late_trigger_field.clear(); g.report_trigger_logged.clear();
    g.tables_changed = false; g.tables_changed_at = 0; g.tables_changed_count = 0; g.report_owed = false; g.change_report_immediate = false; g.report_owed_at = 0;
    if (g.in) {
        compose_changes();
        sync_live_lore_texts();
        fog_disarm();  // Cancel Gate work and restore the primary renderer on its next update.
        queue_change_report();  // review2 N4: registry.json drops the ended world's live rows at the next pump
    }
}
RegistryLiveStatus registry_live_status() {
    std::lock_guard lock(store_mutex());
    RegistryLiveStatus status; status.world = content_held() ? 0 : g.world; status.world_kind = g.world_kind;  // held: not ready yet
    for (const auto& [h, c] : g.changes) { if (!c.order) ++status.drafts; else if (!inactive_now(c)) ++status.active; }
    return status;
}
uint64_t registry_live_world() {
    std::lock_guard lock(store_mutex());
    return content_held() ? 0 : g.world;  // as registry_live_status
}
std::vector<std::pair<uint32_t, std::string>> registry_live_change_refused(KilnOwner owner, uint64_t handle) {
    std::lock_guard lock(store_mutex());
    std::vector<std::pair<uint32_t, std::string>> out;
    const auto it = g.changes.find(handle);
    if (it == g.changes.end() || it->second.owner != owner) return out;
    for (const auto& row : it->second.refused)
        if (!registry::client_only_skip(row)) out.emplace_back(row.n, row.reason);  // a skip is no refusal (review-gate-writes)
    return out;
}

bool fog_height_readable(const std::string& field) {
    std::lock_guard lock(store_mutex());
    return g.in && g.in->regmap && g_fog_live && fog_height_field(field) &&
           fog_height_record(*g.in->regmap, field) && g_fog_live->refusal(field, g.in->regmap.get()).empty();
}

KilnResult registry_live_read(const std::string& reg_name, const std::string& raw_id, const std::string& field, std::string* out,
                              const std::string& exclude_mod, uint64_t world, std::string* null_reason, size_t limit) {
    if (!out) return KILN_ERR_UNAVAILABLE;
    // world: a pass prepared off the world thread (dev.32, Registry.Reauthor) reads in that world only, on any thread, the
    // store's lock held for the one read; never the first use of the base (its decode belongs to the world thread)
    if (!world) {
        {
            std::lock_guard lock(store_mutex());
            if (!on_live_thread()) return KILN_ERR_WRONG_THREAD;
        }
        if (!ensure_live_base()) return KILN_ERR_UNAVAILABLE;
    }
    std::lock_guard lock(store_mutex());
    if (world ? g.world != world : !on_live_thread()) return world ? KILN_ERR_UNAVAILABLE : KILN_ERR_WRONG_THREAD;
    if (!g.in || g.in->prepare) return KILN_ERR_UNAVAILABLE;
    const std::string id = lower(raw_id);
    const auto give_value = [&](const registry::Value& v) -> KilnResult {
        if (limit != SIZE_MAX && registry::text_size(v, limit) > limit) return KILN_ERR_BUFFER_TOO_SMALL;
        *out = v.to_json().dump();
        return KILN_OK;
    };
    const auto* reg_spec = g.in->schema->registry(reg_name);
    const auto* spec = reg_spec ? reg_spec->field(registry::generic_path(field)) : nullptr;
    const size_t bracket = field.find('[');
    if (bracket != std::string::npos) {
        const size_t close = field.find(']', bracket + 1);
        if (close == std::string::npos || field.find('[', bracket + 1) != std::string::npos ||
            field.find(']', close + 1) != std::string::npos)
            return KILN_ERR_INVALID_ARGUMENT;
        const std::string parent = field.substr(0, bracket), index = field.substr(bracket + 1, close - bracket - 1);
        const std::string suffix = field.substr(close + 1);
        if (!reg_spec || (!spec && !suffix.empty()) || (!suffix.empty() && (suffix[0] != '.' || suffix.size() == 1))) return KILN_ERR_INVALID_ARGUMENT;
        std::string mapping_reason;
        if (spec && g.in->regmap->mapping(reg_name, registry::generic_path(field), &mapping_reason) != rmap::Mapping::Mapped) return KILN_ERR_UNAVAILABLE;
        std::string text;
        const KilnResult rc = registry_live_read(reg_name, id, parent, &text, exclude_mod, world);
        if (rc != KILN_OK) return rc;
        const auto list = registry::json::parse(text, nullptr, false);
        if (list.is_null() && index.size() <= 9 && !index.empty() && index.find_first_not_of("0123456789") == std::string::npos)
            *out = registry::no_element(parent, 0, std::stoul(index));  // the entry has no such list
        if (!list.is_array()) return KILN_ERR_INVALID_ARGUMENT;
        auto leaf = [&](const registry::json& entry) -> std::optional<registry::json> {
            if (suffix.empty()) return entry;
            const std::string key = suffix.substr(1);
            if (!entry.is_object()) return std::nullopt;
            if (entry.contains(key)) return entry[key]; // schema struct leaves may contain dots
            const registry::json* value = &entry;
            size_t at = 0;
            while (at < key.size()) {
                size_t end = key.find('.', at); if (end == std::string::npos) end = key.size();
                if (!value->is_object() || !value->contains(key.substr(at, end - at))) return registry::json(nullptr);
                value = &(*value)[key.substr(at, end - at)]; at = end + 1;
            }
            return *value;
        };
        if (index.empty() || index == "*") {
            auto values = registry::json::array();
            for (const auto& entry : list) { auto value = leaf(entry); if (!value) return KILN_ERR_UNAVAILABLE; values.push_back(*value); }
            std::string dumped = values.dump();
            if (limit != SIZE_MAX && dumped.size() > limit) return KILN_ERR_BUFFER_TOO_SMALL;
            *out = std::move(dumped); return KILN_OK;
        }
        if (index.size() > 9) return KILN_ERR_INVALID_ARGUMENT;
        size_t n = 0;
        for (char ch : index) { if (ch < '0' || ch > '9') return KILN_ERR_INVALID_ARGUMENT; n = n * 10 + static_cast<size_t>(ch - '0'); }
        if (n >= list.size()) {
            *out = registry::no_element(parent, list.size(), n);  // the code stays what mods' live reads always got
            return KILN_ERR_NOT_FOUND;
        }
        auto value = leaf(list[n]); if (!value) return KILN_ERR_UNAVAILABLE;
        std::string dumped = value->dump();
        if (limit != SIZE_MAX && dumped.size() > limit) return KILN_ERR_BUFFER_TOO_SMALL;
        *out = std::move(dumped); return KILN_OK;
    }
    if (!spec) return KILN_ERR_INVALID_ARGUMENT;
    std::string why;
    const auto mapping = g.in->regmap->mapping(reg_name, registry::generic_path(field), &why);
    if (reg_name == "fog" && fog_height_field(field) && g_fog_live && !fog_height_record(*g.in->regmap, field))
        return KILN_ERR_UNAVAILABLE;
    // Height has no effective boot reader (weather overwrites it every frame). A qualified live reader sees the same resource composition used in reauthoring.
    if (mapping != rmap::Mapping::Mapped &&
        !(mapping == rmap::Mapping::Unproven && reg_name == "fog" && fog_height_readable(field)))
        return KILN_ERR_UNAVAILABLE;
    // attr-gear: a field one value with another (regmap sameAs: items.chargeTime, arrowSpeed) reads that field, whose chain holds both
    if (const auto sa = g.in->base.same_as.find(reg_name); sa != g.in->base.same_as.end())
        if (const auto to = sa->second.find(field); to != sa->second.end())
            return registry_live_read(reg_name, id, to->second, out, exclude_mod, world, null_reason, limit);
    const registry::FieldRef ref{reg_name, id, field};
    if (std::find(g.in->result.removed.begin(), g.in->result.removed.end(), registry::EntryRef{reg_name, id}) != g.in->result.removed.end()) return KILN_ERR_NOT_FOUND;
    if (spec->type == registry::FieldType::Map) {
        // dev.32 R2d: a raw map reads as the entry's map with each key's value read as one key is; a key that is a named field's
        // place on the entry reads that field (one value); a key the entry does not carry reads null
        std::string map = field, key;
        const bool keyed = registry::map_key_of(field, &map, &key);
        const registry::BaseModel::Entry* be = base_entry(reg_name, id);
        if (!be) return KILN_ERR_NOT_FOUND;
        const auto mv = be->fields.find(map);
        if (mv == be->fields.end()) return KILN_ERR_UNAVAILABLE;  // the start did not read it (RestartRequired for an edit too)
        if (keyed) {
            // a key the base calls a named field's place reads that field while it is its place in this world (review of R2d: a data
            // pack may have moved the field; then the key reads its own config)
            if (const auto cov = be->covers.find(field); cov != be->covers.end() && covered_here(reg_name, id, cov->second, key))
                return registry_live_read(reg_name, id, cov->second, out, exclude_mod, world, null_reason, limit);
            registry::Value cell;
            std::string kind;
            if (!registry::map_cell(mv->second, key, &kind, &cell)) {
                // attr-gear R2: a key the entry lacks reads null, unless an edit adds it (a map that adds keys: items.configs), which
                // reads as any field does, its chain over no value
                if (!spec->adds_keys || !g.in->result.fields.count(registry::FieldRef{reg_name, id, field})) return *out = "null", KILN_OK;
            } else if (registry::map_key_spec(field, kind, {}, spec->applies).read_only) {
                // a kind the raw map only reads (a reference, a scaled config) has no live binding: it reads the base, in a world too,
                // as a read-only field does
                return give_value(cell);
            }
        } else {
            registry::Value m = mv->second;
            for (size_t i = 0; i < m.keys.size(); ++i) {
                // a key that is a named field's place on the entry here says so ("field"), as the stage's read does (review of R2d)
                if (const auto cov = be->covers.find(map + "." + m.keys[i]); cov != be->covers.end() && covered_here(reg_name, id, cov->second, m.keys[i]))
                    registry::map_mark_named(&m.list[i], cov->second);
                std::string text;
                const KilnResult rc = registry_live_read(reg_name, id, map + "." + m.keys[i], &text, exclude_mod, world);
                if (rc != KILN_OK) return rc;
                registry::Value v;
                const auto j = registry::json::parse(text, nullptr, false);
                if (j.is_boolean()) v = registry::Value::boolean(j.get<bool>());
                else if (j.is_number_integer()) v = registry::Value::integer(j.get<int64_t>());
                else if (j.is_number()) v = registry::Value::number(j.get<double>());
                else if (j.is_string()) v = registry::Value::text(j.get<std::string>());
                else continue;  // null or a structured value (a read-only kind): the base's cell stays
                registry::Value& c = m.list[i];
                for (size_t k = 0; k < c.keys.size(); ++k)
                    if (c.keys[k] == "value" && !(c.list[k].kind == registry::Value::Struct)) c.list[k] = v;
            }
            return give_value(m);
        }
    }
    // review4 NS5: a runtime pass reads the value without the reading mod's own registry rows (its stage edits and live
    // changes), so a read-derived assignment restates the mod's intent instead of stacking on its earlier layers.
    const registry::FieldOutcome* own = nullptr;
    if (!exclude_mod.empty())
        if (auto it = g.in->result.fields.find(ref); it != g.in->result.fields.end() &&
            std::any_of(it->second.chain.begin(), it->second.chain.end(), [&](const ChainRow& r) {
                return r.kind == registry::WriterKind::Registry && r.mod == exclude_mod; }))
            own = &it->second;
    auto others = [&](const ChainRow& r) { return !(r.kind == registry::WriterKind::Registry && r.mod == exclude_mod); };
    // review of registry-loot (dev.32): a drop table the world has not loaded yet has no game bytes to read; it reads the value
    // it takes when it loads (its base and the writers' rows, a pass leaving out its own), as before a world. An edit of such a
    // table already waits for it (PendingResource), so a read-derived pass (Loot Rarity Leveler's drop chances) composes the same
    // way instead of faulting whole on UNAVAILABLE while the game has loaded only some of its drop tables.
    std::string table_guid;
    const bool unloaded = g.world && spec->applies != registry::Applies::Restart && kind_of(reg_name) == KILN_CONTENT_DROPS &&
                          !find_entry(reg_name, id, &table_guid) && !table_guid.empty();
    // a raw map key's value is typed by its own spec (its kind on the entry: the chain's, else the base's), never the map's
    std::optional<FieldSpec> key_spec;
    if (registry::is_map_key(field)) key_spec = own && own->raw_spec ? std::optional<FieldSpec>(*own->raw_spec) : map_key_spec_of(ref);
    if (registry::is_map_key(field) && !key_spec)  // attr-gear R2: a key an edit adds is typed as its chain is
        if (const auto it = g.in->result.fields.find(ref); it != g.in->result.fields.end() && it->second.raw_spec) key_spec = *it->second.raw_spec;
    const FieldSpec& vspec = key_spec ? *key_spec : *spec;
    if (own && (!g.world || reg_name == "fog" || spec->applies == registry::Applies::Restart || unloaded)) {
        Value v = own->base;
        for (const ChainRow& r : own->chain)
            if (others(r)) {
                Value next;
                std::string why;
                if (!registry::evaluate({r}, v, vspec, &next, &why)) return *out = why, KILN_ERR_UNAVAILABLE;
                v = std::move(next);
            }
        return give_value(v);
    }
    // a read-only field (items.hasDamage, creatures.kind and arsenal) has no live binding: in a world too it reads the base
    if (!g.world || reg_name == "fog" || spec->applies == registry::Applies::Restart || spec->read_only || unloaded) {
        if (auto it = g.in->result.fields.find(ref); it != g.in->result.fields.end()) return give_value(it->second.result);
        if (const auto added = g.in->result.definitions.find({reg_name, id}); added != g.in->result.definitions.end()) {
            const auto value = added->second.values.find(field);
            if (value == added->second.values.end()) return KILN_ERR_UNAVAILABLE;
            return give_value(value->second);
        }
        if (auto reg = g.in->base.registries.find(reg_name); reg != g.in->base.registries.end())
            for (const auto& entry : reg->second) if (entry.id == id) {
                auto value = entry.fields.find(field);
                if (std::string map, key; value == entry.fields.end() && registry::map_key_of(field, &map, &key)) {
                    // dev.32 R2d: a raw map key as the base holds it (its cell in the entry's map)
                    registry::Value cell;
                    const auto mv = entry.fields.find(map);
                    if (mv == entry.fields.end() || !registry::map_cell(mv->second, key, nullptr, &cell)) return *out = "null", KILN_OK;
                    return give_value(cell);
                }
                if (value == entry.fields.end()) return KILN_ERR_UNAVAILABLE;
                return give_value(value->second);
            }
        return KILN_ERR_NOT_FOUND;
    }
    struct ReadScope {
        ReadScope() { g.reading = true; g.read_absent = false; g.read_fields.clear(); g.read_reason.clear(); g.read_evals.clear(); g.read_stack_evals.clear(); }
        ~ReadScope() { g.reading = false; g.read_capture = false; g.read_exclude.clear(); g.read_fields.clear(); g.read_evals.clear(); g.read_stack_evals.clear(); }
    } scope;
    g.read_exclude = exclude_mod;  // attr-gear R1: an added config's read evaluates the chain without the reader's rows (read_rows)
    registry::FieldOutcome identity;
    if (own) {
        for (const ChainRow& r : own->chain)
            if (r.kind == registry::WriterKind::Registry && others(r)) identity.chain.push_back(r);
        g.read_capture = true;
    }
    if (identity.chain.empty()) identity.chain.push_back({});
    if (key_spec) identity.raw_spec = std::make_shared<const FieldSpec>(*key_spec);  // a raw map key (dev.32 R2d)
    bind(ref, identity);
    const auto it = g.read_fields.find(ref);
    // review2 N6: an id this world does not have is NOT_FOUND, as before a world; UNAVAILABLE is an unreadable field
    // dev.32 (review registry-r2a): an entry that has none of the field (a creature without the component, a perk without a
    // value) reads null in a world as its base does before one, so a runtime pass's typed read is 0, never a failed author
    if (it == g.read_fields.end() && g.read_absent) {
        if (null_reason) *null_reason = g.read_reason;
        return *out = "null", KILN_OK;
    }
    if (it != g.read_fields.end() && !it->second.waiting.empty()) {  // review-abil: a fully claimed timing moment waits
        if (null_reason) *null_reason = it->second.waiting;
        return *out = "null", KILN_OK;
    }
    if (it == g.read_fields.end()) return g.read_reason == "the entry is not in this world" ? KILN_ERR_NOT_FOUND : KILN_ERR_UNAVAILABLE;
    std::vector<SlotBytes> bytes(it->second.slots.size());
    for (size_t i = 0; i < bytes.size(); ++i) {
        const LiveSlot& slot = it->second.slots[i];
        if (own) {  // the slot's layers with the other mods' rows in place of the registry's layer
            const auto ev = g.read_evals.find(slot.addr);
            const auto sev = g.read_stack_evals.find(slot.addr);  // the other mods' generation-1 rows, in the stack band
            if (!store_effective_without_registry(slot.addr, slot.size, ev != g.read_evals.end() ? &ev->second : nullptr, bytes[i].data(),
                                                  sev != g.read_stack_evals.end() ? &sev->second : nullptr))
                return KILN_ERR_UNAVAILABLE;
        } else if (!rd(slot.addr, bytes[i].data(), slot.size)) {
            return KILN_ERR_UNAVAILABLE;
        }
    }
    auto value = it->second.decode(bytes, nullptr);
    if (!value || (value->numeric() && !std::isfinite(value->as_double()))) return KILN_ERR_UNAVAILABLE;
    return give_value(*value);
}

// ============================================================== the Gate's definitions binder (DESIGN 1.1, 8.1) ==========
// kiln.content's live back-end is the definitions binder of kiln.gate: one LAYERED kind per registry (kiln.internal.gate
// register_kind). The Gate forwards a definitions write as BIND_LAYER (its op, value, owner and generation, never composed or
// journaled by the Gate); here it becomes that owner's registry edit, retained as one MANUAL live change per owner, replaced
// whole in one turn at each new write (registry_live_replace), so the owner's layer of each field is its last write, composed
// with every other writer by the registry's rules in the mod's generation. Revoking the owner takes its change out as any live
// change (registry_live_owner_gone).
namespace {
struct GateKind {
    std::string registry;
    std::vector<std::string> names;     // kind-local field index -> Kiln field name
    std::vector<uint32_t> types;         // KILN_REGISTRY_TYPE_*
    std::vector<KilnGateFieldDesc> fields;
    KilnGateKindDesc desc{};
};
std::mutex g_gate_mu;  // leaf: the kinds and the id numbers (never held across a registry call)
std::vector<std::unique_ptr<GateKind>> g_gate_kinds;
std::map<std::string, uint64_t> g_gate_num;  // a Kiln id -> the Gate's number for it (KILN_GATE_KEY_ID's a)
// gate_id_of returns pointers after releasing g_gate_mu. Only append, so concurrent key insertion preserves them.
std::deque<std::string> g_gate_ids;           // and back (number - 1)
struct GateOwner {
    std::string mod;
    uint64_t handle = 0;  // its retained MANUAL change
    std::map<std::tuple<std::string, std::string, std::string>, registry::json> edits;  // (registry, id, field) -> op
};
std::map<KilnOwner, GateOwner> g_gate_owners;  // under store_mutex

// Fog is client-local even when a hosted world's registry lives on the server tick.
// Keep these MANUAL layers separate from the owner's server definitions.
// A write to snow must not move this owner's rain layer above another owner's newer rain.
using FogKey = std::pair<KilnOwner, std::string>;
std::map<FogKey, GateOwner> g_fog_owners;
bool fog_gate_layer(uint64_t handle) {
    return std::any_of(g_fog_owners.begin(), g_fog_owners.end(), [handle](const auto& row) { return row.second.handle == handle; });
}
struct FogGateEdit {
    KilnOwner owner;
    uint32_t generation;
    uint64_t ticket;
    std::string mod, field, source;
    registry::json op;
};
struct FogReceipt {
    uint64_t ticket, after;
};
std::deque<FogGateEdit> g_fog_edits;
std::map<FogKey, FogReceipt> g_fog_receipts;
std::vector<std::pair<uint64_t, KilnGateResult>> g_fog_finished;
std::atomic<bool> g_fog_delivery{false};
// Set under store_mutex with a Gate write of fog, cleared once no edit, receipt or layer is left. A tick without one takes no lock for it.
std::atomic<bool> g_fog_gate_work{false};
decltype(KilnGateInternalApi::complete) g_fog_complete = nullptr;
void fog_finish(uint64_t ticket, const KilnGateResult& result) {
    g_fog_finished.emplace_back(ticket, result);
    g_fog_delivery.store(true, std::memory_order_release);
}
void fog_gate_reset() {
    // Gate drops incoming writes at world stop. Already pending tickets belong to the binder.
    KilnGateResult dropped{};
    dropped.size = sizeof dropped, dropped.outcome = KILN_GATE_DROPPED;
    std::snprintf(dropped.reason, sizeof dropped.reason, "gate:stale_key: the fog world ended before confirmation");
    for (const auto& e : g_fog_edits) fog_finish(e.ticket, dropped);
    for (const auto& [key, receipt] : g_fog_receipts) fog_finish(receipt.ticket, dropped);
    g_fog_edits.clear();
    g_fog_receipts.clear();
    g_fog_owners.clear();
    g_fog_gate_work.store(false, std::memory_order_release);
}

uint32_t gate_type(const FieldSpec& f) {
    switch (f.type) {
        case registry::FieldType::Int: return KILN_REGISTRY_TYPE_INT;
        case registry::FieldType::Float: return KILN_REGISTRY_TYPE_FLOAT;
        case registry::FieldType::Bool: return KILN_REGISTRY_TYPE_BOOL;
        case registry::FieldType::Enum: return KILN_REGISTRY_TYPE_ENUM;
        case registry::FieldType::Id: return KILN_REGISTRY_TYPE_ID;
        default: return KILN_REGISTRY_TYPE_LIST;
    }
}
void gate_refuse(KilnGateResult* out, const std::string& why) {
    out->outcome = KILN_GATE_REFUSED;
    std::snprintf(out->reason, sizeof out->reason, "%s", why.c_str());
}
const std::string* gate_id_of(uint64_t num) {
    std::lock_guard lock(g_gate_mu);
    return num >= 1 && num <= g_gate_ids.size() ? &g_gate_ids[num - 1] : nullptr;
}

KilnResult KILN_CALL gate_resolve_key(void*, KilnStr text, KilnGateKey* out) {
    if (!out || (!text.ptr && text.len)) return KILN_ERR_INVALID_ARGUMENT;
    const std::string id = lower(std::string(text.ptr ? text.ptr : "", text.len));
    if (id.find(':') == std::string::npos || id.size() > 1024) return KILN_ERR_NOT_FOUND;
    std::lock_guard lock(g_gate_mu);
    auto [it, fresh] = g_gate_num.try_emplace(id, g_gate_ids.size() + 1);
    if (fresh) g_gate_ids.push_back(id);
    *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ID, it->second, 0};
    return KILN_OK;
}
KilnResult KILN_CALL gate_format_key(void*, const KilnGateKey* key, char* buf, size_t cap, size_t* len) {
    const std::string* id = key ? gate_id_of(key->a) : nullptr;
    if (!id) return KILN_ERR_NOT_FOUND;
    return registry::stage::copy_out(*id, buf, cap, len);
}
KilnResult gate_definition_read(const GateKind& k, const std::string& id, uint32_t field, std::string* text) {
    if (k.registry == "fog") {
        std::lock_guard lock(store_mutex());
        if (!on_live_thread()) return registry_live_read(k.registry, id, k.names[field], text, {}, g.world);
    }
    return registry_live_read(k.registry, id, k.names[field], text);
}
KilnResult KILN_CALL gate_read_json(void* user, const KilnGateKey* key, uint32_t field, char* buf, size_t cap, size_t* len) {
    const auto* k = static_cast<const GateKind*>(user);
    const std::string* id = key ? gate_id_of(key->a) : nullptr;
    if (!k || !id || field >= k->names.size()) return KILN_ERR_INVALID_ARGUMENT;
    std::string text;
    const KilnResult rc = gate_definition_read(*k, *id, field, &text);
    return rc == KILN_OK ? registry::stage::copy_out(text, buf, cap, len) : rc;
}
KilnResult KILN_CALL gate_read(void* user, const KilnGateKey* key, uint32_t field, KilnContentValue* out) {
    const auto* k = static_cast<const GateKind*>(user);
    const std::string* id = key ? gate_id_of(key->a) : nullptr;
    if (!k || !id || !out || field >= k->names.size()) return KILN_ERR_INVALID_ARGUMENT;
    std::string text;
    if (const KilnResult rc = gate_definition_read(*k, *id, field, &text); rc != KILN_OK) return rc;
    const auto j = registry::json::parse(text, nullptr, false);
    *out = KilnContentValue{};
    if (j.is_boolean()) out->type = KILN_CV_BOOL, out->i = j.get<bool>(), out->f = static_cast<double>(out->i);
    else if (j.is_number_integer()) out->type = KILN_CV_INT, out->i = j.get<int64_t>(), out->f = static_cast<double>(out->i);
    else if (j.is_number()) out->type = KILN_CV_FLOAT, out->f = j.get<double>();
    else return KILN_ERR_INVALID_ARGUMENT;  // a list, id or name: read_json
    return KILN_OK;
}
// store_mutex held, on the registry thread
KilnResult gate_apply(const std::string& reg, const std::string& id, const std::string& field, const std::string& mod,
                      const std::string& source, const registry::json& op, const KilnGateBindWrite* w, KilnGateResult* out) {
    const bool fog = reg == "fog";
    // a generation the order rows do not name (a plugin's or native mod's owner): the Gate's word for it
    if (w->generation == KILN_GATE_GEN_STACK && !g.in->generations.count(mod)) g.in->generations[mod] = 1;
    GateOwner& o = fog ? g_fog_owners[{w->owner, field}] : g_gate_owners[w->owner];
    if (fog && o.handle && !g.changes.count(o.handle)) o = {};
    o.mod = mod;
    auto edits = o.edits;
    edits[{reg, id, field}] = op;
    registry::json list = registry::json::array();
    for (const auto& [where, e] : edits)
        list.push_back({{"registry", std::get<0>(where)}, {"select", {{"id", std::get<1>(where)}}}, {"field", std::get<2>(where)}, {"op", e}});
    const std::string ir = registry::json{{"ir", 1}, {"mod", mod}, {"stage", "alter"}, {"source", "gate: " + source}, {"edits", list}}.dump();
    uint64_t h = 0;
    RegistryLiveReply reply;
    if (const KilnResult rc = registry_live_begin(w->owner, mod, KILN_REGISTRY_LIVE_MANUAL, &h); rc != KILN_OK)
        return gate_refuse(out, "gate:refused: the registry took no change now (" + std::to_string(rc) + ")"), KILN_OK;
    std::string report;  // a submit's reply says how many edits it took ({"accepted", "refused": [{"n", "reason"}]})
    if (registry_live_submit(w->owner, h, ir, &reply, &report) != KILN_OK || reply.refused || !reply.accepted) {
        RegistryLiveReply ignored;
        registry_live_revert(w->owner, h, &ignored);
        const auto r = registry::json::parse(report, nullptr, false);
        std::string why = "the registry refused the edit";
        if (r.is_object() && r.contains("refused") && r["refused"].is_array() && !r["refused"].empty() && r["refused"][0].contains("reason"))
            why = r["refused"][0]["reason"].get<std::string>();
        return gate_refuse(out, "gate:refused: " + why), KILN_OK;
    }
    KilnResult rc = KILN_OK;
    if (o.handle) {
        RegistryLiveTurn turn;
        turn.commit = {{w->owner, h}}, turn.replaced = {{w->owner, o.handle}};
        std::vector<RegistryLiveReply> replies;
        rc = registry_live_replace(turn, &replies);
        if (rc == KILN_OK && !replies.empty()) reply = replies[0];
        if (rc != KILN_OK) rc = registry_live_commit(w->owner, h, &reply);  // the earlier change went with a reload: this one alone
    } else {
        rc = registry_live_commit(w->owner, h, &reply);
    }
    // live fog: a fog change waits for the renderer's next fog update (PendingResource): kept, and the Gate says pending
    const bool fog_wait = fog && rc == KILN_OK && reply.outcome == RegistryLiveOutcome::PendingResource && fog_pending("live:" + std::to_string(h) + ":");
    if (rc != KILN_OK || (fog ? !fog_wait : reply.outcome != RegistryLiveOutcome::Applied && reply.outcome != RegistryLiveOutcome::PendingWorld))
        return gate_refuse(out, "gate:refused: " + (reply.reason.empty() ? "the registry did not apply the edit (" + std::to_string(rc) + ")" : reply.reason)), KILN_OK;
    if (fog_wait) {
        out->outcome = KILN_GATE_PENDING;
        auto& prior = g_fog_receipts[{w->owner, field}];
        if (prior.ticket) {
            KilnGateResult dropped{};
            dropped.size = sizeof dropped;
            gate_refuse(&dropped, "gate:superseded: a newer fog layer replaced this edit before confirmation");
            dropped.outcome = KILN_GATE_DROPPED;
            fog_finish(prior.ticket, dropped);
        }
        prior = {w->ticket, g_fog_live->updates()};
    }
    o.handle = h;
    o.edits = std::move(edits);
    return KILN_OK;
}
KilnResult KILN_CALL gate_write(void* user, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
    const auto* k = static_cast<const GateKind*>(user);
    if (!k || !key || !w || !out) return KILN_ERR_INVALID_ARGUMENT;
    out->outcome = KILN_GATE_APPLIED, out->reason[0] = 0;
    if (w->bind != KILN_GATE_BIND_LAYER) return gate_refuse(out, "gate:use_a_layer: a definitions field takes layers only"), KILN_OK;
    const std::string* id = gate_id_of(key->a);
    if (!id || w->field >= k->names.size()) return gate_refuse(out, "gate:no_key: no such entry or field"), KILN_OK;
    std::string mod;
    if (registry::stage::bound_owner(w->owner, &mod) != KILN_OK) return gate_refuse(out, "gate:revoked: the write's owner is bound to no mod"), KILN_OK;
    // the op as the registry's IR has it: a value (a list, id or name from json), or a relative op of a number
    registry::json value;
    if (w->json.len) value = registry::json::parse(std::string(w->json.ptr, w->json.len), nullptr, false);
    else if (w->value.type == KILN_CV_BOOL) value = w->value.i != 0;
    else if (w->value.type == KILN_CV_INT) value = w->value.i;
    else if (w->value.type == KILN_CV_FLOAT || w->value.type == KILN_CV_TIME) value = w->value.f;
    if (value.is_discarded() || value.is_null()) return gate_refuse(out, "gate:range: no value to write"), KILN_OK;
    registry::json op = value;
    if (w->op == KILN_GATE_OP_ADD) op = {{"add", value}};
    else if (w->op == KILN_GATE_OP_MUL) op = {{"mul", value}};
    else if (w->op != KILN_GATE_OP_SET) return gate_refuse(out, "gate:range: an op is set, add or mul"), KILN_OK;
    std::lock_guard lock(store_mutex());
    if (!g.in) return gate_refuse(out, "gate:unmapped: the registry is not ready"), KILN_OK;
    const std::string source = w->source.len ? std::string(w->source.ptr, w->source.len) : std::string("gate");
    if (k->registry == "fog") {
        if (*id != "game:fog" || !g.world || !g_fog_session)
            return gate_refuse(out, "gate:no_key: fog needs game:fog in a client world"), KILN_OK;
        if (!g_fog_complete || !w->ticket || !g_fog_live || !g_fog_live->updates || !g_fog_live->sample)
            return gate_refuse(out, "gate:no_binder: cannot confirm a fog edit"), KILN_OK;
        g_fog_gate_work.store(true, std::memory_order_release);
        if (!on_live_thread()) {
            g_fog_edits.push_back({w->owner, w->generation, w->ticket, mod, k->names[w->field], source, std::move(op)});
            out->outcome = KILN_GATE_PENDING;
            return KILN_OK;
        }
    }
    return gate_apply(k->registry, *id, k->names[w->field], mod, source, op, w, out);
}

bool fog_layer_current(const FogKey& key) {
    const auto it = g_fog_owners.find(key);
    if (it == g_fog_owners.end() || retired(key.first)) return false;
    const auto field = g.in->result.fields.find({"fog", "game:fog", key.second});
    if (field == g.in->result.fields.end()) return false;
    const auto prefix = "live:" + std::to_string(it->second.handle) + ":";
    // A later absolute edit can completely hide this layer. A sample of that edit is no
    // confirmation of ours. Relative operations above our row still compose with it.
    // The composer keeps both fog groups in evaluation order. A startup stack
    // row can mask a legacy live edit, but its label can never identify a ticket.
    for (auto row = field->second.chain.rbegin(); row != field->second.chain.rend(); ++row) {
        if (row->kind != registry::WriterKind::Registry) continue;
        if (registry::is_live_registry_row(*row) && row->source.starts_with(prefix)) return true;
        if (row->op.set || row->op.base_game) return false;
    }
    return false;
}
void fog_gate_pump() {
    if (!g_fog_gate_work.load(std::memory_order_acquire) || store_locked_here()) return;
    std::lock_guard lock(store_mutex());
    if (!g.in || !g.world || !g_fog_session || !on_live_thread()) return;
    if (!g_fog_complete) return;
    while (!g_fog_edits.empty()) {
        auto e = std::move(g_fog_edits.front());
        g_fog_edits.pop_front();
        KilnGateBindWrite w{};
        w.owner = e.owner, w.generation = e.generation, w.ticket = e.ticket;
        KilnGateResult r{};
        r.size = sizeof r, r.outcome = KILN_GATE_APPLIED;
        if (retired(e.owner)) {
            gate_refuse(&r, "gate:revoked: the fog layer's owner retired");
            r.outcome = KILN_GATE_DROPPED;
        } else gate_apply("fog", "game:fog", e.field, e.mod, e.source, e.op, &w, &r);
        if (r.outcome != KILN_GATE_PENDING) fog_finish(e.ticket, r);
    }
    std::erase_if(g_fog_receipts, [](const auto& row) {
        const auto& [key, receipt] = row;
        const auto& field = key.second;
        KilnGateResult r{};
        r.size = sizeof r;
        if (!fog_layer_current(key)) {
            gate_refuse(&r, "gate:superseded: the fog layer has ended or another value overrides it");
            r.outcome = KILN_GATE_DROPPED;
        } else {
            float value = 0;
            using Sample = FogLiveHooks::Sample;
            const auto state = g_fog_live->sample(field, g.world, receipt.after, &value);
            if (state == Sample::Waiting) return false;
            if (state == Sample::Applied) {
                r.outcome = KILN_GATE_APPLIED;
                r.after.type = KILN_CV_FLOAT, r.after.f = value;
            } else {
                gate_refuse(&r, "gate:uncertain: this update skipped the fog field. The layer is retained");
                r.outcome = KILN_GATE_UNCERTAIN;
            }
        }
        fog_finish(receipt.ticket, r);
        return true;
    });
    std::erase_if(g_fog_owners, [](const auto& row) { return !g.changes.contains(row.second.handle); });
    if (g_fog_edits.empty() && g_fog_receipts.empty() && g_fog_owners.empty()) g_fog_gate_work.store(false, std::memory_order_release);
}
}  // namespace

// Gate::process_layer marks a ticket pending only after the binder returns. The host's
// registry thread may already have an answer by then. Deliver from the next client Pre
// (or the client lifecycle boundary), never from that other thread or under store_mutex.
void fog_client_pre() {
    if (!g_fog_delivery.load(std::memory_order_acquire) || store_locked_here()) return;
    decltype(g_fog_finished) finished;
    {
        std::lock_guard lock(store_mutex());
        finished.swap(g_fog_finished);
        g_fog_delivery.store(false, std::memory_order_release);
    }
    for (const auto& [ticket, result] : finished) g_fog_complete(ticket, &result);
}

void fog_client_event(uint32_t event, uint32_t session) {
    if (event != KILN_WORLD_STOPPING && event != KILN_WORLD_STARTED) return;
    {
        std::lock_guard lock(store_mutex());
        if (event == KILN_WORLD_STOPPING && session != g_fog_session) return;
        if (event == KILN_WORLD_STARTED && session == g_fog_session) return;
        if (g_fog_session) {
            fog_disarm();
            fog_expire_world(g.world_kind == KILN_WORLD_SERVER);
        }
        g_fog_session = event == KILN_WORLD_STARTED ? session : 0;
        g_fog_refresh = g_fog_session && g.world;
    }
    fog_client_pre();
}

std::vector<const KilnGateKindDesc*> registry_live_gate_kinds(const registry::Schema& schema) {
    std::lock_guard lock(g_gate_mu);
    if (g_gate_kinds.empty())
        for (const auto& [name, rs] : schema.registries) {
            auto k = std::make_unique<GateKind>();
            k->registry = name;
            for (const auto& [fname, f] : rs.fields) {
                if (fname.find("[]") != std::string::npos || f.type == registry::FieldType::Struct) continue;
                k->names.push_back(fname);
                k->types.push_back(gate_type(f));
            }
            k->fields.resize(k->names.size());
            size_t i = 0;
            for (const auto& [fname, f] : rs.fields) {
                if (fname.find("[]") != std::string::npos || f.type == registry::FieldType::Struct) continue;
                KilnGateFieldDesc& d = k->fields[i];
                d.name = KilnStr{k->names[i].data(), k->names[i].size()};
                d.type = k->types[i];
                d.applies = f.applies == registry::Applies::Now ? KILN_REGISTRY_APPLIES_NOW
                          : f.applies == registry::Applies::WorldLoad ? KILN_REGISTRY_APPLIES_WORLDLOAD : KILN_REGISTRY_APPLIES_RESTART;
                // review-base3 (R2d x G2): a raw map (buffs.configs) reads whole as JSON, as a list does, and is never written whole
                // (the registry edits one key, "configs.0x<id>", which no Gate field names yet: G5a/G13): read-only at the Gate, so a
                // whole-map write is refused up front (gate:read_only) instead of queued and refused with a key the Gate cannot address
                const bool raw_map = f.type == registry::FieldType::Map;
                d.flags = KILN_GATE_F_LAYERED | (f.read_only || raw_map ? KILN_GATE_F_READ_ONLY : 0u) | (d.type == KILN_REGISTRY_TYPE_LIST ? KILN_GATE_F_LIST : 0u);
                d.save = KILN_GATE_SAVE_SESSION;  // definitions are not saved: mods author them again (DESIGN 2.5)
                d.mapping = KILN_REGISTRY_MAPPED;  // the registry's own mapping refuses an unmapped field's edit with its reason
                d.min = f.min.value_or(1.0), d.max = f.max.value_or(f.min ? 1e308 : 0.0);
                if (!f.min && f.max) d.min = -1e308;
                ++i;
            }
            KilnGateKindDesc& d = k->desc;
            d.size = sizeof(KilnGateKindDesc), d.space = KILN_GATE_SPACE_DEF;
            d.registry = KilnStr{k->registry.data(), k->registry.size()};
            d.fields = k->fields.data(), d.field_count = static_cast<uint32_t>(k->fields.size());
            d.key_kind = KILN_GATE_KEY_ID, d.world_kind = KILN_WORLD_SERVER, d.side = KILN_SIDE_SERVER;
            if (name == "fog") d.world_kind = KILN_WORLD_CLIENT, d.side = KILN_SIDE_CLIENT;
            d.hold_point = KILN_GATE_POINT_PRE, d.flags = KILN_GATE_KIND_LAYERED | KILN_GATE_KIND_NO_SAVE;
            d.user = k.get();
            d.resolve_key = &gate_resolve_key, d.format_key = &gate_format_key, d.read = &gate_read, d.read_json = &gate_read_json;
            d.write = &gate_write;
            g_gate_kinds.push_back(std::move(k));
        }
    std::vector<const KilnGateKindDesc*> out;
    for (const auto& k : g_gate_kinds) out.push_back(&k->desc);
    return out;
}

size_t registry_live_gate_register(const KilnGateInternalApi* t, KilnOwner service, const registry::Schema& schema) {
    static bool done = false;  // once per process (a kind outlives the starts: its fields are the schema's)
    if (done || !t || t->header.version != KILN_GATE_INTERNAL_VERSION || t->kind_desc_size != sizeof(KilnGateKindDesc) ||
        t->bind_write_size != sizeof(KilnGateBindWrite) || t->header.size < offsetof(KilnGateInternalApi, register_kind) + sizeof(t->register_kind))
        return 0;
    done = true;
    size_t n = 0;
    if (t->header.size >= offsetof(KilnGateInternalApi, complete) + sizeof(t->complete)) g_fog_complete = t->complete;
    for (const KilnGateKindDesc* d : registry_live_gate_kinds(schema)) {
        uint32_t kind = 0, first = 0;
        if (t->register_kind(service, d, &kind, &first) == KILN_OK) ++n;
        else LOGW("registry: the Gate did not take the %.*s definitions kind", static_cast<int>(d->registry.len), d->registry.ptr);
    }
    LOGI("registry: %zu definitions registries are kinds of the Gate (their writes become registry layers)", n);
    return n;
}

// ============================================================== G4: the Gate's Content front-ends (code_frontend.cpp) ==========
// A mod built for the Gate's code write of a member path (ContentEntry.Set, Content.Apply, block rules) is its registry edit where
// a Kiln field maps that path one to one: the regmap row of exactly that one path, mapped on this build, a value Kiln does not
// convert (int, float, bool, time) or an enum (its game names as Kiln's). Read only: the caller makes the live change.
bool registry_live_content_field(const std::string& registry, const std::string& path, const registry::json& value, std::string* field,
                                 registry::json* kiln_value, std::string* why) {
    std::shared_ptr<const rmap::RegMap> rm;
    std::shared_ptr<const registry::Schema> schema;
    {
        std::lock_guard lock(store_mutex());
        if (!g.in || !g.in->regmap || !g.in->schema) return *why = "the registry is not ready", false;
        rm = g.in->regmap, schema = g.in->schema;
    }
    return registry_one_to_one(*rm, *schema, registry, path, value, field, kiln_value, why);
}

bool registry_one_to_one(const rmap::RegMap& rm, const registry::Schema& schema, const std::string& registry, const std::string& path,
                         const registry::json& value, std::string* field, registry::json* kiln_value, std::string* why) {
    std::string key, err;
    if (!registry::raw_key(path, &key, &err)) return *why = err, false;
    const auto reg = rm.registries.find(registry);
    const registry::RegistrySpec* rs = schema.registry(registry);
    if (reg == rm.registries.end() || !rs) return *why = "no registry " + registry + " on this game build", false;
    for (const auto& [fn, row] : reg->second.rows) {
        // a second name of another field's place (regmap sameAs: arrowSpeed for launch.speed) is never what a member path means:
        // an edit naming arrowSpeed gives an item without one an Arrow Speed tooltip row
        if (row.paths.size() != 1 || fn.find("[]") != std::string::npos || row.backend == rmap::Backend::None || !row.same_as.empty()) continue;
        std::string k;
        if (!registry::raw_key(row.paths[0], &k, &err) || k != key) continue;
        const registry::FieldSpec* f = rs->field(fn);
        std::string reason;
        if (!f || f->read_only || f->ops == registry::FieldOps::None) return *why = registry + "." + fn + " is read-only", false;
        if (rm.mapping(registry, fn, &reason) != rmap::Mapping::Mapped)
            return *why = registry + "." + fn + " is not proven on this game build" + (reason.empty() ? "" : " (" + reason + ")"), false;
        if (row.conv == "int" || row.conv == "float" || row.conv == "bool" || row.conv == "time" || (row.conv == "enum" && value.is_null())) {
            *field = fn, *kiln_value = value;  // (a null value: the field alone, as a reset asks it)
            return true;
        }
        if (row.conv == "enum") {  // the game's name as Kiln's; an enum takes a value, not a relative op
            const registry::json& v = value.is_object() && value.contains("set") && value.size() == 1 ? value["set"] : value;
            if (!v.is_string()) return *why = registry + "." + fn + " takes a name", false;
            for (const auto& [kname, gname] : row.values)
                if (lower(gname) == lower(v.get<std::string>())) return *field = fn, *kiln_value = kname, true;
            return *why = registry + "." + fn + ": \"" + v.get<std::string>() + "\" is no value Kiln names", false;
        }
        return *why = registry + "." + fn + " is the member through a conversion of Kiln's (" + row.conv + "), not one to one", false;
    }
    return *why = "no Kiln field of " + registry + " is the member " + path + " one to one on this game build", false;
}

// gate-writes-loops: a turn re-binds every field (put_all); a field's layer reads its own slot below it, and only these read others:
// a formula's inputs (bind_formula: items.power and items.armor.* read itemLevelRange.minLevel and damageSetup.speedMod, the rows'
// other paths) and the other bound of a level range (save_check reads levels.min with levels.max). A binding that fails over such
// a read names its change's row, and a retained MANUAL change leaves whole (reject_unbound_changes): every entry of it changes.
bool registry_live_field_alone(const std::string& registry, const std::string& field, bool* shows_row) {
    if (shows_row) *shows_row = false;
    if (registry == "items" && (field == "levels.min" || field == "levels.max")) return false;  // save_check
    std::lock_guard lock(store_mutex());
    if (!g.in || !g.in->regmap) return false;
    static std::weak_ptr<const rmap::RegMap> known_for;  // a regmap's answers (store_mutex): a write asks once per field
    static std::map<std::pair<std::string, std::string>, std::pair<bool, bool>> known;  // (alone, shows a row)
    if (known_for.lock() != g.in->regmap) known.clear(), known_for = g.in->regmap;
    const auto [it, fresh] = known.try_emplace({registry, field}, false, false);
    if (!fresh) {
        if (shows_row) *shows_row = it->second.second;
        return it->second.first;
    }
    const auto reg = g.in->regmap->registries.find(registry);
    if (reg == g.in->regmap->registries.end()) return false;
    const auto row = reg->second.rows.find(field);
    std::string key, err;
    if (row == reg->second.rows.end() || row->second.paths.size() != 1 || !registry::raw_key(row->second.paths[0], &key, &err)) return false;
    const auto within = [](const std::string& a, const std::string& b) {  // the same member, or one inside the other
        return a.size() >= b.size() && a.compare(0, b.size(), b) == 0 && (a.size() == b.size() || a[b.size()] == '.' || a[b.size()] == '[');
    };
    // one value with the field (arrowSpeed with launch.speed): one place, one chain, no other binding
    const auto one_value = [&](const std::string& fn, const rmap::Row& r) {
        return fn == field || r.same_as == field || fn == row->second.same_as;
    };
    bool alone = true, tooltip = false;
    for (const auto& [fn, r] : reg->second.rows) {
        if (one_value(fn, r)) {
            tooltip = tooltip || r.row_loca;
            continue;
        }
        for (const std::string& p : r.paths)
            if (std::string k; registry::raw_key(p, &k, &err) && (within(k, key) || within(key, k))) alone = false;
    }
    it->second = {alone, tooltip};
    if (shows_row) *shows_row = tooltip;
    return alone;
}

bool registry_live_entry_id(const std::string& registry, const std::string& name, const std::string& guid, std::string* id) {
    std::lock_guard lock(store_mutex());
    if (!g.in) return false;
    const std::string game = "game:" + lower(name), prefix = registry + "|";
    const auto named = g.in->ids.find(prefix + game);
    if (named != g.in->ids.end() && lower(named->second) == guid) return *id = game, true;
    if (const auto it = g.kiln_by_guid.find(prefix + guid); it != g.kiln_by_guid.end()) return *id = it->second, true;
    // an entry a mod added through the registry, over a base prepared late: its ids hold the game's entries only (find_entry)
    if (g.in->added_guid)
        for (const registry::EntryRef& ref : g.in->result.added)
            if (ref.registry == registry && !g.in->ids.count(prefix + ref.id) &&
                lower(g.in->added_guid(registry == "loot" ? "items" : registry, ref.id)) == guid)
                return *id = ref.id, true;
    // review of own-item-edits: from here on the name alone; it may only name an entry the registry knows no GUID of, and never
    // one it knows as another entry (a write refused is a code write, one on the wrong entry is a bug nobody sees)
    uint8_t bytes[16] = {};
    const bool has_guid = guid_parse(guid, bytes) && std::any_of(bytes, bytes + 16, [](uint8_t b) { return b != 0; });
    if (named != g.in->ids.end()) {
        if (!named->second.empty()) return false;
        if (!has_guid) return *id = game, true;  // buffs, skills: their names hold their number
    }
    // loot: known by its item's number (two items of one name have two ids); kiln.content gives it its item's GUID
    if (has_guid)
        if (const auto it = g.kiln_of.find(num_key(registry, fnv1a(bytes, 16))); it != g.kiln_of.end())
            if (const auto known = g.in->ids.find(prefix + it->second); known == g.in->ids.end() || known->second.empty()) return *id = it->second, true;
    if (named != g.in->ids.end()) return false;
    // a base that still waits (a caller inside the store's lock could not prepare it, codefront::ready): its ids are not all
    // there yet; by the name, which the turn that prepares it composes as before, where only one entry has it
    if (!g.in->prepare) return false;
    if (const uint32_t kind = kind_of(registry))
        for (const Entry& e : reg(kind).entries)
            if (e.name.size() == name.size() && lower(e.name) == lower(name) && lower(guid_text(e.guid)) != guid) return false;
    return *id = name.find(':') == std::string::npos ? game : lower(name), true;
}

// gate-writes-loops: compose_changes composes the changes in turn order, each over the ones before it; a turn's candidate gets the
// next order. The last one composed, replaced, composes over the same changes again: nothing of theirs moves.
bool registry_live_change_on_top(KilnOwner owner, uint64_t handle) {
    std::lock_guard lock(store_mutex());
    if (!handle) return true;
    const auto it = g.changes.find(handle);
    if (it == g.changes.end() || it->second.owner != owner || !it->second.order || retired(owner) || inactive_now(it->second)) return false;
    return std::none_of(g.changes.begin(), g.changes.end(), [&](const auto& kv) { return kv.second.order > it->second.order; });
}

bool registry_live_ensure_base() { return ensure_live_base(); }

uint8_t registry_live_generation(const std::string& mod) {
    std::lock_guard lock(store_mutex());
    if (!g.in) return 0;
    const auto it = g.in->generations.find(mod);
    return it == g.in->generations.end() ? 0 : it->second;
}

}  // namespace kc
