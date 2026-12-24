// SPDX-License-Identifier: MIT
// The saved records' engine (gate_save.h) on the Gate core (G1a, gate_host.h): the Core seam over kiln::gate's persistence
// calls. Header-only: gate_save_service.cpp attaches it once the core's implementation is in the tree (the core calls
// set_core at its init); test-gate-save.sh checks it against the frozen gate_host.h with a stand-in of those calls.
// The server world's records (KILN_WORLD_SERVER: a dedicated server, and the world a client hosts).
#pragma once
#include <cstring>
#include <map>

#include "gate_host.h"
#include "gate_save.h"

namespace kiln::gate_save {

class HostCore final : public Core {
public:
    explicit HostCore(uint32_t world_kind = KILN_WORLD_SERVER) : world_(world_kind) {}

    static KilnContentValue cv(const Value& v) {
        KilnContentValue c{};
        c.type = v.type;
        c.i = v.i;
        c.f = v.f;
        std::memcpy(c.guid, v.guid, 16);
        return c;
    }
    static Value val(const KilnContentValue& c) {
        Value v;
        v.type = c.type;
        v.i = c.i;
        v.f = c.f;
        std::memcpy(v.guid, c.guid, 16);
        return v;
    }

    std::vector<std::string> registries() override {
        snapshot();
        std::vector<std::string> out;
        for (const auto& [r, list] : records_) out.push_back(r);
        return out;
    }
    bool fields(const std::string&, FieldTable&) override { return false; }  // the core lists no fields: migrate_record

    void records(const std::string& registry, std::vector<LiveRecord>& out) override {
        out.clear();
        if (auto it = records_.find(registry); it != records_.end()) out = it->second;
    }

    Migration migrate_record(const std::string& registry, Record& r, bool& known) override {
        known = true;
        const uint32_t by_id = r.field ? gate::field_by_lock_id(registry, r.field) : 0;
        if (!by_id) return Migration::Unknown;  // the core keeps no retired list: a retired id reads as unknown (parked)
        return gate::field_by_name(registry, r.name) == by_id ? Migration::Same : Migration::Renamed;
    }

    // The order rows (set_mod_order: Kiln.Host's order as kiln.content passes it, every ordered mod "loaded", sent before
    // any mod loads) say loaded or failed; their silence is no evidence (plugins and hosted packages are in no row).
    // Kiln.Saves' answer (managed mods, kiln-core's native mods) wins over them in the engine: it knows which failed.
    OwnerState owner_state(const std::string& mod) override {
        // G5b: a hosted package whose host tells which of its packages are installed (kiln-emf)
        if (const auto h = gate::hosted_state(mod)) return *h == gate::ModState::Loaded ? OwnerState::Loaded : OwnerState::Absent;
        switch (gate::mod_state(mod)) {
            case gate::ModState::Loaded: return OwnerState::Loaded;
            case gate::ModState::Failed: return OwnerState::Installed;
            default: return OwnerState::Unknown;
        }
    }

    bool persist_key(const std::string& registry, uint32_t lock_id, const Key& live, std::string& text) override {
        const uint32_t field = gate::field_by_lock_id(registry, lock_id);
        if (!field) return false;
        const KilnGateKey k{sizeof(KilnGateKey), live.kind, live.a, live.b};
        return gate::persist_key(field, k, &text) == KILN_OK && !text.empty();
    }
    Match match_key(const std::string& registry, uint32_t lock_id, const std::string& text, Key& live) override {
        const uint32_t field = gate::field_by_lock_id(registry, lock_id);
        if (!field) return Match::NoMatcher;
        KilnGateKey k{sizeof(KilnGateKey), 0, 0, 0};
        const KilnResult rc = gate::match_key(field, text, &k);
        if (rc == KILN_ERR_UNAVAILABLE) return Match::NoMatcher;
        if (rc == KILN_ERR_NOT_FOUND) return Match::Unmatched;
        if (rc != KILN_OK) return Match::Waiting;
        live = Key{k.kind, k.a, k.b};
        return Match::Matched;
    }

    bool alive(const std::string& registry, uint32_t lock_id, const Key& live) override {
        const uint32_t field = gate::field_by_lock_id(registry, lock_id);
        if (!field) return true;  // no field here: the core's refusal says so
        return gate::key_alive(field, KilnGateKey{sizeof(KilnGateKey), live.kind, live.a, live.b}) == 1;
    }

    bool restore_field(const std::string& registry, uint32_t lock_id) override {
        const uint32_t field = lock_id ? gate::field_by_lock_id(registry, lock_id) : 0;
        return field != 0 && (gate::field_flags(field) & KILN_GATE_F_RESTORE) != 0;
    }

    Applied adopt(const std::string& registry, const Record& r, const Key& live, std::string& reason) override {
        gate::Record g;
        if (!build(registry, r, live, g, reason)) return Applied::Refused;
        return gate::restore(g, &reason) == KILN_OK ? Applied::Adopted : Applied::Refused;
    }
    Applied remove(const std::string& registry, const Record& r, const Key& live, std::string&, std::string& reason) override {
        gate::Record g;
        if (!build(registry, r, live, g, reason)) return Applied::Refused;
        if (gate::remove_absent(g) != KILN_OK) {
            reason = "gate:refused: the core did not take the removal";
            return Applied::Refused;
        }
        return Applied::Queued;  // reverted or kept at the next turn, compare-before-write (the core's removed[] says which)
    }
    void note_parked(const std::string& registry, const std::string& key, const std::string& mod, const std::string& why) override {
        gate::report_unmatched(registry, key, mod, why);
    }

private:
    void snapshot() {
        records_.clear();
        gate::for_each_record(world_, true, [this](const gate::Record& g) {
            if (g.lock_id == 0 || (g.flags & KILN_GATE_SESSION)) return;  // a field without an ids.lock id cannot be found again
            LiveRecord lr;
            lr.saved_input = g.saved_input;
            lr.field = g.lock_id;
            lr.name = g.field_name;
            lr.key = Key{g.key.kind, g.key.a, g.key.b};
            lr.owner = g.mod;
            lr.generation = g.generation;
            lr.kind = g.hold ? Kind::Hold : Kind::Once;
            lr.hold = g.hold ? g.hold_kind : kHoldNone;
            lr.lo = val(g.lo);
            lr.hi = val(g.hi);
            lr.cadence = g.cadence;
            lr.removal = g.removal == KILN_GATE_REMOVAL_KEEP ? kRemovalKeep : kRemovalRevert;
            lr.base = val(g.base);
            lr.last = val(g.last);
            if (!g.last_json.empty()) {  // a list row: its lists (JSON arrays) are the values
                lr.base = Value{};
                lr.base.list = g.base_json;
                lr.last = Value{};
                lr.last.list = g.last_json;
            }
            lr.game.count = g.game_count;
            lr.game.step = g.game_step;
            lr.game.last = val(g.game_last);
            lr.released = g.released;
            records_[g.registry].push_back(std::move(lr));
        });
    }
    bool build(const std::string& registry, const Record& r, const Key& live, gate::Record& g, std::string& reason) const {
        if (!r.lo.list.empty() || !r.hi.list.empty()) {
            reason = "gate:not_exact: a hold's bounds are scalar values (a list field has no holds)";
            return false;
        }
        g.saved_input = std::make_shared<Record>(r);
        g.world_kind = world_;
        g.field = gate::field_by_lock_id(registry, r.field);
        if (!g.field) {
            reason = "gate:unmapped: no field with ids.lock id " + std::to_string(r.field) + " in " + registry;
            return false;
        }
        g.key = KilnGateKey{sizeof(KilnGateKey), live.kind, live.a, live.b};
        g.registry = registry;
        g.field_name = r.name;
        g.lock_id = r.field;
        g.mod = r.owner;
        g.label = r.owner;
        g.generation = r.generation;
        g.hold = r.kind == Kind::Hold;
        g.hold_kind = r.hold;
        g.lo = cv(r.lo);
        g.hi = cv(r.hi);
        g.cadence = r.cadence;
        g.removal = r.removal == kRemovalKeep ? KILN_GATE_REMOVAL_KEEP : KILN_GATE_REMOVAL_REVERT;
        g.base = cv(r.base);
        g.last = cv(r.last);
        g.base_json = r.base.list;  // a list row's lists (the core restores the row and, for a value its binder keeps,
        g.last_json = r.last.list;  // writes the list back; a removal compares them as JSON)
        g.game_count = r.game.count;
        g.game_step = r.game.step;
        g.game_last = cv(r.game.last);
        g.released = r.released;
        return true;
    }

    uint32_t world_;
    std::map<std::string, std::vector<LiveRecord>> records_;
};

}  // namespace kiln::gate_save
