// SPDX-License-Identifier: MIT
// kiln.content: the registry's mapping check (review2 N7): the stage (stage.cpp refuse_unmapped) and the live back-end
// (registry_live.cpp, when no stage check is installed) refuse the same edits for the same reasons. Header-only so the
// live back-end's host tests run production's guard without the stage.
#pragma once
#include <string>
#include <vector>

#include "ir.h"
#include "regmap.h"

namespace kc::registry {

inline std::string unmapped_lower(std::string s) {
    for (char& c : s) c = static_cast<char>(c >= 'A' && c <= 'Z' ? c - 'A' + 'a' : c);
    return s;
}

// Every edit of b naming a field this build has no verified mapping for, and every entry add/remove (no back-end in this
// release), is moved from b into *refused with its reason; the rest stays in b in order.
inline void refuse_unmapped_edits(const map::RegMap& rm, const Schema& schema, Batch* b, std::vector<Refusal>* refused, bool entry_backend = false) {
    std::vector<Edit> kept;
    for (Edit& e : b->edits) {
        std::string reason;
        // G13: a declared registry ("<mod>:<name>", DESIGN 6.2) has no game mapping: Kiln holds its values. Its entries may be added
        // (without "like") and removed where its schema says so; composition checks the rest as for any registry.
        if (e.registry.find(':') != std::string::npos) {
            const RegistrySpec* rs = schema.registry(e.registry);
            if (rs && e.entry == EntryOp::Add && !rs->add) reason = e.registry + " takes no entries from mods (its declaration says entry.add false); this edit was not applied";
            else if (rs && e.entry == EntryOp::Remove && !rs->remove) reason = e.registry + "'s entries cannot be removed (its declaration says entry.remove false); this edit was not applied";
            else if (!e.raw.empty()) reason = e.registry + " is a declared registry: it has no game paths (raw edits are the game's registries'); this edit was not applied";
            if (reason.empty()) {
                kept.push_back(std::move(e));
                continue;
            }
            Refusal r{b->mod, b->source, b->stage, e.n, reason, ""};
            r.registry = e.registry;
            if (e.entry == EntryOp::Add) r.entry = e.registry + "|" + unmapped_lower(e.add_id);
            refused->push_back(std::move(r));
            continue;
        }
        // A client-owned edit in a side-both mod is personal on the client, not a failed shared edit on the server.
        const RegistrySpec* edit_registry = schema.registry(e.registry);
        const std::string field_path = e.element.on ? (e.element.leaf.empty() ? e.element.list : e.element.list + "[]." + e.element.leaf) : e.field;
        const FieldSpec* edit_field = edit_registry ? edit_registry->field(field_path) : nullptr;
        const auto entry_source = rm.registries.find(e.registry);
        if (rm.side == "server" && ((edit_field && edit_field->side == "client") ||
            (entry_source != rm.registries.end() && entry_source->second.entries.side == "client"))) {
            const bool is_raw = field_path.empty() && !e.raw.empty();
            if (is_raw) {
                for (const auto& op : e.raw)
                    refused->push_back(Refusal{b->mod, b->source, b->stage, e.n, CLIENT_ONLY_SKIP_REASON, "",
                                               e.registry, e.select.id, op.path, true});
            } else {
                refused->push_back(Refusal{b->mod, b->source, b->stage, e.n, CLIENT_ONLY_SKIP_REASON, "",
                                           e.registry, e.select.id, field_path, false});
            }
            continue;
        }
        auto unmapped = [&](const std::string& field) {
            if (field.empty() || is_raw_field(field)) return false;
            const RegistrySpec* rs = schema.registry(e.registry);
            const FieldSpec* f = rs ? rs->field(field) : nullptr;
            if (!f || f->read_only) return false;  // compose names an unknown or read-only field itself
            return rm.mapping(e.registry, generic_path(field), &reason) != map::Mapping::Mapped;
        };
        bool bad = false;
        // review finding 1 (ruling 2026-11-21): no back-end removes a game entry or creates a mod's in this release (P2 builds it):
        // every entry add and remove is refused here, before composition, so nothing is reported as done and nothing is removed
        // with it (a recipe needing a removed item stays); a reference to a refused add names this refusal
        if (e.entry != EntryOp::None && !entry_backend) {
            bad = true;
            reason = e.registry + " " + (e.entry == EntryOp::Add ? "add " + e.add_id : "remove " + e.select.id) +
                     ": entry add and remove have no back-end in this release (no game entry is removed and no new entry is created); this edit was not applied";
        } else if (e.entry == EntryOp::Add) {
            // dev.32 round 3 (G6): every registry whose schema has entry add (its back-end's support is the stage's own check)
            const RegistrySpec* added_to = schema.registry(e.registry);
            if (!added_to || !added_to->add || e.like.empty()) {
                bad = true; reason = e.registry + " add requires a registry with entry add and an explicit like Kiln id";
            }
            for (const auto& [k, v] : e.add_fields) {
                if (bad) break;
                bad = unmapped(k);
                const auto* rs = schema.registry(e.registry);
                const auto* field = rs ? rs->field(k) : nullptr;
                if (!bad && field && field->element == FieldType::Struct && v.kind == Value::List)
                    for (const auto& element : v.list) for (const auto& leaf : element.keys) {
                        if (bad) break;
                        bad = unmapped(k + "[]." + leaf);
                    }
            }
        } else if (e.entry == EntryOp::Remove && e.registry == "items") {
            for (const char* field : {"entries[].chance", "entries[].weight"}) {
                if (rm.mapping("drops", field, &reason) != map::Mapping::Mapped) {
                    bad = true; reason = "drop tables not proven on this build; item removal was not applied"; break;
                }
            }
            if (!bad) for (const char* field : {"inputs", "outputs", "inputs[].item", "outputs[].item"}) {
                if (rm.mapping("recipes", field, &reason) != map::Mapping::Mapped) {
                    bad = true; reason = "recipe dependencies not proven on this build; item removal was not applied"; break;
                }
            }
        } else if (e.raw.empty() && e.entry != EntryOp::Remove) {
            bad = unmapped(e.element.on ? (e.element.leaf.empty() ? e.element.list : e.element.list + "[]." + e.element.leaf) : e.field);
        }
        if (!bad) {
            kept.push_back(std::move(e));
            continue;
        }
        Refusal r{b->mod, b->source, b->stage, e.n, reason, ""};
        // the place, as compose's refusals name it (the join's registry part asks which field a refusal hit: stage.cpp finish)
        r.registry = e.registry;
        r.raw = !e.element.on && e.field.empty() && !e.raw.empty();
        r.field = e.element.on || !e.field.empty() ? e.field : r.raw ? e.raw.front().path : "";
        if (e.entry == EntryOp::Add) r.entry = e.registry + "|" + unmapped_lower(e.add_id);
        refused->push_back(std::move(r));
    }
    b->edits = std::move(kept);
}

}  // namespace kc::registry
