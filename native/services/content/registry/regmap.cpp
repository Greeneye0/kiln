// SPDX-License-Identifier: MIT
// kiln.content registry stage: the regmap's reader, the routing rule and the entries' Kiln ids (regmap.h).
#include "regmap.h"

#include <algorithm>
#include <cctype>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <set>
#include <sstream>

#include "../../../core/src/services/boot_gamedata.h"

#include "element_num.h"
#include "schema.g.h"

namespace kc::registry::map {

namespace {

std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

bool read_of(const std::string& s, Read* r) {
    if (s == "now") return *r = Read::Now, true;
    if (s == "worldLoad") return *r = Read::WorldLoad, true;
    if (s == "restart") return *r = Read::Restart, true;
    if (s == "never") return *r = Read::Never, true;
    if (s == "unknown") return *r = Read::Unknown, true;
    return false;
}

const char* read_name(Read r) {
    return r == Read::Now ? "now" : r == Read::WorldLoad ? "worldLoad" : r == Read::Restart ? "restart" : r == Read::Never ? "never" : "unknown";
}

bool is_conv(const std::string& c) {
    return std::any_of(std::begin(kConvs), std::end(kConvs), [&](const char* k) { return c == k; });
}

const gen::Field* schema_field(const std::string& registry, const std::string& field) {
    for (const gen::Field& f : gen::kFields)
        if (registry == f.registry && field == f.path) return &f;
    return nullptr;
}

bool is_hex_guid(const std::string& g) {
    if (g.size() != 36) return false;
    for (size_t i = 0; i < g.size(); ++i) {
        const bool dash = i == 8 || i == 13 || i == 18 || i == 23;
        if (dash ? g[i] != '-' : !std::isxdigit(static_cast<unsigned char>(g[i])) || std::isupper(static_cast<unsigned char>(g[i]))) return false;
    }
    return true;
}

bool id_char(char c) { return (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.'; }

std::string str(const json& j, const char* k) { return j.contains(k) && j[k].is_string() ? j[k].get<std::string>() : std::string(); }

}  // namespace

bool is_kiln_id(const std::string& id) {
    if (id.empty() || id.size() > 256) return false;
    const auto colon = id.find(':');
    if (colon == std::string::npos || colon == 0 || !(std::islower(static_cast<unsigned char>(id[0])) || std::isdigit(static_cast<unsigned char>(id[0]))))
        return false;
    for (size_t i = 0; i < colon; ++i)
        if (!id_char(id[i])) return false;
    size_t end = id.size();
    const auto tilde = id.find('~', colon + 1);
    if (tilde != std::string::npos) {
        const size_t n = id.size() - tilde - 1;
        if (n < 8 || n > 32) return false;
        for (size_t i = tilde + 1; i < id.size(); ++i)
            if (!std::isxdigit(static_cast<unsigned char>(id[i])) || std::isupper(static_cast<unsigned char>(id[i]))) return false;
        end = tilde;
    }
    if (end == colon + 1) return false;
    for (size_t i = colon + 1; i < end; ++i)
        if (!id_char(id[i])) return false;
    return true;
}

bool Aliases::is_removed(const std::string& registry, const std::string& id, std::string* build) const {
    const auto it = removed.find(registry + "|" + id);
    if (it == removed.end()) return false;
    if (build) *build = it->second;
    return true;
}

bool load_common(const json& doc, RegistryMap* out, std::vector<std::string>* errs) {
    *out = RegistryMap{};
    if (!doc.is_object() || !doc.contains("regmap") || doc["regmap"] != 1) return errs->push_back("a regmap file has \"regmap\": 1"), false;
    out->registry = str(doc, "registry");
    if (out->registry.empty()) return errs->push_back("a regmap file names its \"registry\""), false;
    const std::string& r = out->registry;
    const json e = doc.value("entries", json::object());
    static const char* const ekeys[] = {"kind", "resourceType", "array", "resourceGuid", "name", "guid", "id", "unnamed", "nameFrom", "key", "keyMember", "withComponent",
                                        "sources", "traits", "side"};
    for (const auto& [k, v] : e.items())
        if (std::none_of(std::begin(ekeys), std::end(ekeys), [&](const char* x) { return k == x; })) errs->push_back(r + ": entries: unknown member \"" + k + "\"");
    if (e.contains("side")) out->entries.side = str(e, "side");
    if (out->entries.side != "both" && out->entries.side != "server" && out->entries.side != "client")
        return errs->push_back(r + ": entries.side is both, server or client"), false;
    const std::string kind = str(e, "kind");
    out->entries.kind = kind == "array"    ? EntryKind::Array
                        : kind == "single" ? EntryKind::Single
                        : kind == "hooks"  ? EntryKind::Hooks
                        : kind == "arrays" ? EntryKind::Arrays
                        : kind == "loreNotes" ? EntryKind::LoreNotes
                        : kind == "resources" ? EntryKind::Resources
                                              : EntryKind::Resource;
    if (kind != "resource" && kind != "array" && kind != "single" && kind != "hooks" && kind != "arrays" && kind != "loreNotes" && kind != "resources")
        errs->push_back(r + ": entries.kind is resource, array, single, hooks, arrays, loreNotes or resources");
    out->entries.resource_type = str(e, "resourceType");
    const bool hooks = out->entries.kind == EntryKind::Hooks;
    if (out->entries.kind == EntryKind::Arrays) {
        // the sources say where the entries are; the kind has no root type of its own
        if (!out->entries.resource_type.empty()) errs->push_back(r + ": entries of kind arrays name their types in sources, not resourceType");
        const json sources = e.value("sources", json::array());
        if (!sources.is_array() || sources.empty()) errs->push_back(r + ": entries.sources lists the game sources of kind arrays");
        else
            for (const json& sj : sources) {
                static const char* const skeys[] = {"resourceType", "array", "id", "unnamed", "usedBy", "side"};
                EntrySource s;
                s.kind = EntryKind::Array;
                if (!sj.is_object()) { errs->push_back(r + ": entries.sources holds objects"); continue; }
                for (const auto& [k, v] : sj.items())
                    if (std::none_of(std::begin(skeys), std::end(skeys), [&](const char* x) { return k == x; }))
                        errs->push_back(r + ": entries.sources: unknown member \"" + k + "\"");
                if (sj.contains("side")) s.side = str(sj, "side");
                if (s.side != "both" && s.side != "server" && s.side != "client")
                    return errs->push_back(r + ": entries.sources[].side is both, server or client"), false;
                if (out->entries.side != "both" && s.side != "both" && out->entries.side != s.side)
                    return errs->push_back(r + ": entries.sources[].side conflicts with entries.side"), false;
                s.resource_type = str(sj, "resourceType"), s.array = str(sj, "array"), s.id = str(sj, "id"), s.unnamed = str(sj, "unnamed");
                if (s.resource_type.empty() || s.array.empty()) errs->push_back(r + ": each entries.sources item names resourceType and array");
                // an element without an id member is named by what uses it (usedBy), never by its index: an index moves
                // when a game update inserts an element, and an edit naming it would then reach another table
                if (sj.contains("usedBy")) {
                    const json& u = sj["usedBy"];
                    static const char* const ukeys[] = {"array", "index", "id"};
                    if (!u.is_object()) errs->push_back(r + ": entries.sources[].usedBy is an object");
                    else
                        for (const auto& [k, v] : u.items())
                            if (std::none_of(std::begin(ukeys), std::end(ukeys), [&](const char* x) { return k == x; }))
                                errs->push_back(r + ": entries.sources[].usedBy: unknown member \"" + k + "\"");
                    if (u.is_object()) s.used_by_array = str(u, "array"), s.used_by_index = str(u, "index"), s.used_by_id = str(u, "id");
                    if (s.used_by_array.empty() || s.used_by_index.empty() || s.used_by_id.empty())
                        errs->push_back(r + ": entries.sources[].usedBy names the array that uses the elements, its index member and its id member");
                }
                if (s.id.empty() == s.used_by_array.empty())
                    errs->push_back(r + ": each entries.sources item names its elements by their id member or by usedBy (one of them)");
                if (s.unnamed.find("%08x") == std::string::npos || s.unnamed.find("%u") != std::string::npos)
                    errs->push_back(r + ": a source's unnamed pattern takes its key (\"%08x\": the id, or usedBy's id) and may take its resource's GUID "
                                        "(\"%.8s\"); an index is no stable name");
                out->entries.sources.push_back(std::move(s));
            }
    } else if (out->entries.kind == EntryKind::Resources) {
        // whole resources of several types: each source says its type, how its entries are named and which ones count
        if (!out->entries.resource_type.empty()) errs->push_back(r + ": entries of kind resources name their types in sources, not resourceType");
        const json sources = e.value("sources", json::array());
        if (!sources.is_array() || sources.empty()) errs->push_back(r + ": entries.sources lists the game sources of kind resources");
        else
            for (const json& sj : sources) {
                static const char* const skeys[] = {"resourceType", "name", "unnamed", "withComponent", "namedBy", "namePrefix"};
                EntrySource s;
                s.kind = EntryKind::Resource;
                if (!sj.is_object()) { errs->push_back(r + ": entries.sources holds objects"); continue; }
                for (const auto& [k, v] : sj.items())
                    if (std::none_of(std::begin(skeys), std::end(skeys), [&](const char* x) { return k == x; }))
                        errs->push_back(r + ": entries.sources: unknown member \"" + k + "\"");
                s.resource_type = str(sj, "resourceType"), s.name = str(sj, "name"), s.unnamed = str(sj, "unnamed");
                s.named_by = str(sj, "namedBy"), s.name_prefix = str(sj, "namePrefix");
                if (s.resource_type.empty() || s.unnamed.find("%.8s") == std::string::npos)
                    errs->push_back(r + ": each entries.sources item of kind resources names resourceType and an unnamed pattern over its GUID (\"%.8s\")");
                if (sj.contains("withComponent")) {
                    const json& wc = sj["withComponent"];
                    if (!wc.is_array() || wc.empty() || s.resource_type != "keen::ecs::TemplateResource")
                        errs->push_back(r + ": entries.sources[].withComponent is a list of component types (a template source)");
                    else
                        for (const json& c : wc) {
                            if (c.is_string() && !c.get<std::string>().empty()) s.with_component.push_back(c.get<std::string>());
                            else errs->push_back(r + ": entries.sources[].withComponent names component types");
                        }
                }
                out->entries.sources.push_back(std::move(s));
            }
    } else {
        if (e.contains("sources")) errs->push_back(r + ": entries.sources is for kinds arrays and resources");
        if (hooks && !out->entries.resource_type.empty()) errs->push_back(r + ": entries of kind hooks have no resourceType (their values are Kiln's hooks)");
        if (hooks && out->entries.unnamed.empty() && str(e, "unnamed").empty()) errs->push_back(r + ": entries of kind hooks name their one entry (\"unnamed\")");
        if (!hooks && out->entries.resource_type.empty()) errs->push_back(r + ": entries.resourceType names the game's root type");
    }
    out->entries.array = str(e, "array"), out->entries.resource_guid = str(e, "resourceGuid");
    out->entries.name = str(e, "name"), out->entries.guid = str(e, "guid"), out->entries.id = str(e, "id");
    out->entries.unnamed = str(e, "unnamed"), out->entries.name_from = str(e, "nameFrom"), out->entries.key = str(e, "key");
    out->entries.key_member = str(e, "keyMember");
    if (!out->entries.key_member.empty() && out->entries.key != "items") errs->push_back(r + ": entries.keyMember goes with \"key\": \"items\"");
    if (out->entries.kind == EntryKind::Array && out->entries.array.empty()) errs->push_back(r + ": entries.array names the member that holds the entries");
    if (out->entries.kind == EntryKind::LoreNotes) {  // model::lore_notes reads both; the cache follows both
        if (out->entries.resource_type != "keen::JournalRegistryResource")
            errs->push_back(r + ": entries of kind loreNotes read keen::JournalRegistryResource");
        for (const char* type : {"keen::JournalRegistryResource", "keen::ecs::TemplateResource"}) {
            EntrySource one;
            one.resource_type = type;
            out->entries.sources.push_back(std::move(one));
        }
    }
    if (e.contains("withComponent")) {  // template roots only: the entries are the templates holding one of these components
        const json& wc = e["withComponent"];
        if (!wc.is_array() || wc.empty() || out->entries.kind != EntryKind::Resource) errs->push_back(r + ": entries.withComponent is a list of component types (resource entries)");
        else
            for (const json& c : wc) {
                if (c.is_string() && !c.get<std::string>().empty()) out->entries.with_component.push_back(c.get<std::string>());
                else errs->push_back(r + ": entries.withComponent names component types");
            }
    }
    if (e.contains("traits")) {  // template roots only: a Kiln trait by the components a template holds (dev.32 R3c)
        const json& tr = e["traits"];
        if (!tr.is_object() || out->entries.kind != EntryKind::Resource || out->entries.resource_type != "keen::ecs::TemplateResource")
            errs->push_back(r + ": entries.traits maps a Kiln trait to component types (template entries)");
        else
            for (const auto& [trait, comps] : tr.items()) {
                if (!comps.is_array() || comps.empty()) { errs->push_back(r + ": entries.traits." + trait + " is a list of component types"); continue; }
                for (const json& c : comps)
                    if (c.is_string() && !c.get<std::string>().empty()) out->entries.trait_components[trait].push_back(c.get<std::string>());
                    else errs->push_back(r + ": entries.traits." + trait + " names component types");
            }
    }
    if (out->entries.kind == EntryKind::Single && !is_hex_guid(out->entries.resource_guid)) errs->push_back(r + ": entries.resourceGuid is the one resource's GUID");
    static const char* const rkeys[] = {"paths", "conv", "values", "formula", "config", "read", "backend", "clientNeeds", "state", "reason", "evidence", "resize",
                                        "programs", "meaning", "meaningReason", "needs", "numRange", "live", "row", "format", "signed", "rowBase", "sameAs",
                                        "resourceType", "sortBy"};
    const json rows = doc.value("rows", json::object());
    for (const auto& [field, j] : rows.items()) {
        const std::string q = r + "." + field;
        if (!j.is_object()) { errs->push_back(q + ": a row is an object"); continue; }
        bool ok = true;
        for (const auto& [k, v] : j.items())
            if (std::none_of(std::begin(rkeys), std::end(rkeys), [&](const char* x) { return k == x; }))
                errs->push_back(q + ": unknown member \"" + k + "\""), ok = false;
        if (!schema_field(r, field)) errs->push_back(q + ": the schema has no such field"), ok = false;
        Row row;
        row.field = field;
        const std::string state = j.value("state", std::string("mapped"));
        row.state = state == "unproven" ? RowState::Unproven : state == "unmapped" ? RowState::Unmapped : RowState::Mapped;
        if (state != "mapped" && state != "unproven" && state != "unmapped") errs->push_back(q + ": state is mapped, unproven or unmapped"), ok = false;
        row.reason = str(j, "reason"), row.evidence = str(j, "evidence");
        if (row.state != RowState::Mapped && row.reason.empty()) errs->push_back(q + ": an " + state + " row says why (\"reason\")"), ok = false;
        if (row.state == RowState::Unmapped) {
            if (ok) out->rows[field] = row;
            continue;
        }
        row.conv = str(j, "conv");
        if (is_kiln_valued(row.conv)) {
            // G11b / attr-gear / dev.33.37: Kiln's own value, held by a Kiln service: no game member, so no paths; live, of its one registry
            if (j.contains("paths")) errs->push_back(q + ": a " + row.conv + " row names no game member (no paths)"), ok = false;
            const std::string want_reg = row.conv == "visibilityRange" ? "creatures" : row.conv == "fishingCatchCount" ? "fishing" : "items";
            if (r != want_reg || str(j, "backend") != "live")
                errs->push_back(q + ": a " + row.conv + " row is Kiln's value of " + want_reg + ", backend live"), ok = false;
        } else if (!j.contains("paths") || !j["paths"].is_array() || j["paths"].empty()) errs->push_back(q + ": paths names the game's members"), ok = false;
        else
            for (const json& p : j["paths"]) {
                if (!p.is_string() || p.get<std::string>().empty()) { errs->push_back(q + ": a path is a member name"), ok = false; continue; }
                row.paths.push_back(p.get<std::string>());
            }
        if (!is_conv(row.conv)) errs->push_back(q + ": conv \"" + row.conv + "\" is not one of regmap/README.md's conversions"), ok = false;
        if (!read_of(str(j, "read"), &row.read)) errs->push_back(q + ": read is now, worldLoad, restart, never or unknown"), ok = false;
        const std::string be = str(j, "backend");
        row.backend = be == "live" ? Backend::Live : be == "boot" ? Backend::Boot : be == "hook" ? Backend::Hook : Backend::None;
        if (be != "live" && be != "boot" && be != "none" && be != "hook") errs->push_back(q + ": backend is live, boot, hook or none"), ok = false;
        // a hooks registry's values are written by Kiln's hooks only; a resource's never are
        if ((row.backend == Backend::Hook) != (hooks && be != "none")) errs->push_back(q + ": the hook back-end serves the rows of a hooks registry, and only it does"), ok = false;
        if (j.contains("clientNeeds") && !j["clientNeeds"].is_boolean()) errs->push_back(q + ": clientNeeds is true or false"), ok = false;
        row.client_needs = j.value("clientNeeds", false);
        if (j.contains("resize") && !j["resize"].is_boolean()) errs->push_back(q + ": resize is true or false"), ok = false;
        row.resize = j.contains("resize") && j["resize"].is_boolean() && j["resize"].get<bool>();
        if (row.resize && (row.conv != "list" || row.backend != Backend::Boot))
            errs->push_back(q + ": resize is for a list row of the boot back-end"), ok = false;
        if (j.contains("values")) {
            if (!j["values"].is_object()) errs->push_back(q + ": values maps Kiln names to the game's"), ok = false;
            else
                for (const auto& [k, v] : j["values"].items()) row.values[k] = v.is_string() ? v.get<std::string>() : std::string();
        }
        if ((row.conv == "enum" || row.conv == "flags" || row.conv == "optionalEnum") && row.values.empty())
            errs->push_back(q + ": an " + row.conv + " row maps its Kiln names (\"values\")"), ok = false;
        row.formula = str(j, "formula"), row.config = str(j, "config");
        if (row.conv == "formula" && row.formula.empty()) errs->push_back(q + ": a formula row names its formula"), ok = false;
        if (row.conv == "impactConfig" && row.config.empty()) errs->push_back(q + ": an impactConfig row names its config"), ok = false;
        // dev.32: the config id by the entry's program ("config": "program", buffs.tick.interval): [the configurations, the program]
        if (j.contains("programs")) {
            if (!j["programs"].is_object() || row.config != "program") errs->push_back(q + ": programs is for an impactConfig row whose config is \"program\""), ok = false;
            else
                for (const auto& [g, id] : j["programs"].items()) {
                    const std::string v = id.is_string() ? id.get<std::string>() : std::string();
                    const bool hex_id = v.size() == 10 && v.rfind("0x", 0) == 0 &&
                                        std::all_of(v.begin() + 2, v.end(), [](char c) { return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'); });
                    if (!is_hex_guid(g) || g != lower(g) || !hex_id)
                        errs->push_back(q + ": programs maps a program's GUID (lower case) to a config id (0x and 8 hex digits)"), ok = false;
                    else
                        row.programs[g] = v;
                }
        }
        if (row.conv == "impactConfig" && row.config == "program" && (row.programs.empty() || row.paths.size() != 2))
            errs->push_back(q + ": a program config row has the configurations and the program as paths and maps each program it knows (\"programs\")"), ok = false;
        // one named bit of a bitmask, a bool (creatures.tameable); read-only until Kiln has a writer of one bit
        if (row.conv == "flag" && (row.values.size() != 1 || row.paths.size() != 1 || (row.backend != Backend::None && row.backend != Backend::Live)))
            errs->push_back(q + ": a flag row maps one Kiln name to one bit of its bitmask (\"values\"), read only or live"), ok = false;
        if (row.conv == "component" && (row.values.size() != row.paths.size() || row.backend != Backend::None))
            errs->push_back(q + ": a component row is read-only and maps one Kiln name to each of its component types (\"values\")"), ok = false;
        // dev.32 R2d: a raw map's row, the configurations, says that what a key means is not proven; no other row says it
        row.meaning = str(j, "meaning"), row.meaning_reason = str(j, "meaningReason");
        if (row.conv == "configMap" && (row.meaning != "unproven" || row.meaning_reason.empty() || row.paths.size() != 1))
            errs->push_back(q + ": a raw map row has one path, the configurations, and says its meaning is unproven (\"meaning\", \"meaningReason\")"), ok = false;
        if (row.conv != "configMap" && (j.contains("meaning") || j.contains("meaningReason")))
            errs->push_back(q + ": meaning is for a raw map's row (a named field's meaning is proven)"), ok = false;
        // whether the template holds one component, a bool (dev.32 R3c); written at the start only (the boot back-end adds or
        // removes it on its copy), "needs": the components a template must hold to be given it
        if (row.conv == "hasComponent" && (row.paths.size() != 1 || row.paths[0].find_first_of(".[") != std::string::npos || row.backend == Backend::Live))
            errs->push_back(q + ": a hasComponent row names one component type and is written at the start only (backend boot or none)"), ok = false;
        // the entries linked with an entry (dev.32 R3c, skills.links): [its incoming link ids, its outgoing link ids], read-only
        // dev.32 G6b: read-only, or live (a link taken away; one added is kiln.skills' at the start)
        if (row.conv == "nodeLinks" && (row.paths.size() != 2 || (row.backend != Backend::None && row.backend != Backend::Live)))
            errs->push_back(q + ": a nodeLinks row names the entry's two lists of link ids (incoming, outgoing), read-only or live"), ok = false;
        // EMBER Q1a: a ref row whose one path is a whole number ("numRange": [lo, hi]), read-only (a write would have to keep the
        // reference that goes with the number in step); regmap_check.py checks the same
        if (j.contains("numRange")) {
            const json& nr = j["numRange"];
            const bool shape = nr.is_array() && nr.size() == 2 && nr[0].is_number_unsigned() && nr[1].is_number_unsigned() &&
                               nr[0].get<uint64_t>() <= nr[1].get<uint64_t>() && nr[1].get<uint64_t>() <= 0xffffffffull;
            if (row.conv != "ref" || !shape || row.paths.size() != 1 || row.backend != Backend::None)
                errs->push_back(q + ": numRange is [lo, hi] (whole numbers from 0, lo <= hi) on a read-only ref row with one path, the number"), ok = false;
            else
                row.num_range = true, row.num_lo = nr[0].get<uint32_t>(), row.num_hi = nr[1].get<uint32_t>();
        }
        if (j.contains("resourceType")) {
            row.resource_type = str(j, "resourceType");
            if (out->entries.kind != EntryKind::Resources ||
                std::none_of(out->entries.sources.begin(), out->entries.sources.end(),
                             [&](const EntrySource& s) { return s.resource_type == row.resource_type; }))
                errs->push_back(q + ": resourceType is one of the source types of a kind resources registry"), ok = false;
        }
        if (j.contains("sortBy")) {
            row.sort_by = str(j, "sortBy");
            if (row.conv != "list" || row.backend != Backend::Boot || row.sort_by.empty())
                errs->push_back(q + ": sortBy names a member of the elements of a list row of the boot back-end"), ok = false;
        }
        if (j.contains("needs")) {
            if (!j["needs"].is_array() || (row.conv != "hasComponent" && !(out->entries.kind == EntryKind::Resources && is_kiln_valued(row.conv))))
                errs->push_back(q + ": needs is the list of component types of a hasComponent row, or of a Kiln-valued row of kind resources"), ok = false;
            else
                for (const json& c : j["needs"]) {
                    if (!c.is_string() || c.get<std::string>().empty()) errs->push_back(q + ": needs is a list of component types"), ok = false;
                    else row.needs.push_back(c.get<std::string>());
                }
        }
        // 0.2.0-dev.32.3 (cstock-live step 2): a boot hasComponent row whose value set after the start goes through a Kiln
        // overlay ("live": "baseStock", storage.craftingStock); regmap_check.py checks the same
        if (j.contains("live")) {
            const std::string live = j["live"].is_string() ? j["live"].get<std::string>() : std::string();
            if (std::none_of(std::begin(kLiveOverlays), std::end(kLiveOverlays), [&](const char* x) { return live == x; }) ||
                row.conv != "hasComponent" || row.backend != Backend::Boot || !live_overlay_row(r, field, live))
                errs->push_back(q + ": live names a Kiln overlay (baseStock) of its registered boot hasComponent row (storage.craftingStock)"), ok = false;
            else
                row.live = live;
        } else if (row.conv == "hasComponent" && row.backend == Backend::Boot) {
            for (const LiveOverlayRow& o : kLiveOverlayRows)
                if (r == o.registry && field == o.field) row.live = o.overlay;  // regmap.h: until the next proof names it
        }
        // attr-gear: an item field's tooltip row (an item config field, a float member's row such as arrowSpeed's, a tooltipRow
        // field); regmap_check.py checks the same
        if (j.contains("row") || j.contains("format") || j.contains("signed") || j.contains("rowBase")) {
            const std::string loca = j.contains("row") && j["row"].is_string() ? j["row"].get<std::string>() : std::string();
            const bool hex_id = loca.size() == 10 && loca.rfind("0x", 0) == 0 &&
                                std::all_of(loca.begin() + 2, loca.end(), [](char c) { return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'); });
            const std::string fmt = j.contains("format") && j["format"].is_string() ? j["format"].get<std::string>() : std::string();
            if (r != "items" || !(row.conv == "impactConfig" || row.conv == "float" || row.conv == "tooltipRow") || !hex_id ||
                !row_format_of(fmt, &row.row_format))
                errs->push_back(q + ": row (0x and the row's 8 hex digits) and format (Normal, Percentage, Duration, DurationMilliseconds or Float) "
                                    "name an item field's tooltip row; signed and rowBase go with them"), ok = false;
            else
                row.row_loca = static_cast<uint32_t>(std::stoul(loca.substr(2), nullptr, 16));
            if (j.contains("signed")) {
                if (!j["signed"].is_boolean()) errs->push_back(q + ": signed is true or false"), ok = false;
                else row.row_signed = j["signed"].get<bool>();
            }
            if (j.contains("rowBase")) {
                if (!j["rowBase"].is_number() || !(j["rowBase"].get<double>() > 0)) errs->push_back(q + ": rowBase is a number above 0"), ok = false;
                else row.row_base = j["rowBase"].get<double>();
            }
        }
        if (row.conv == "tooltipRow" && (!row.row_loca || row.paths.size() != 1))
            errs->push_back(q + ": a tooltipRow row names the item's list of rows (one path) and its row (\"row\", \"format\")"), ok = false;
        if (j.contains("sameAs")) {
            if (!j["sameAs"].is_string() || j["sameAs"].get<std::string>().empty() || j["sameAs"].get<std::string>() == field)
                errs->push_back(q + ": sameAs names another field of the registry"), ok = false;
            else
                row.same_as = j["sameAs"].get<std::string>();
        }
        if (ok) out->rows[field] = std::move(row);
    }
    // attr-gear: a sameAs row maps its target's place (the same paths, conversion and config), and its target is no sameAs row
    for (const auto& [field, row] : out->rows) {
        if (row.same_as.empty()) continue;
        const auto t = out->rows.find(row.same_as);
        if (t == out->rows.end() || !t->second.same_as.empty() || t->second.paths != row.paths || t->second.conv != row.conv || t->second.config != row.config)
            errs->push_back(r + "." + field + ": sameAs names a row of the same registry with the same paths, conv and config, which has no sameAs of its own");
    }
    return true;
}

bool load_record(const json& doc, BuildRecord* out, std::vector<std::string>* errs) {
    *out = BuildRecord{};
    const size_t before = errs->size();
    if (!doc.is_object() || !doc.contains("regmap") || doc["regmap"] != 1) return errs->push_back("a regmap record has \"regmap\": 1"), false;
    out->side = str(doc, "side");
    if (out->side != "server" && out->side != "client") errs->push_back("record: side is server or client");
    out->exe_sha256 = str(doc, "exeSha256");
    if (out->exe_sha256.size() != 64 || !std::all_of(out->exe_sha256.begin(), out->exe_sha256.end(), [](char c) { return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'); }))
        errs->push_back("record: exeSha256 is the exe's SHA-256 in 64 lower-case hex digits");
    out->game_build = str(doc, "gameBuild"), out->steam_build = str(doc, "steamBuild"), out->proof = str(doc, "proof");
    // A layout carry to another exe cannot establish the same world-load headroom.
    // Ignore missing or malformed advisory metadata without affecting registry edits.
    if (const auto a = doc.find("templateAdvisory"); out->side == "client" && a != doc.end() && a->is_object() &&
        str(*a, "measuredExeSha256") == out->exe_sha256 && a->contains("warnAt") && a->at("warnAt").is_number_unsigned())
        out->template_advisory_at = a->at("warnAt").get<uint64_t>();
    out->regmap_digest = str(doc, "regmapDigest");
    if (doc.contains("regmapDigest") && (out->regmap_digest.size() != 64 ||
                                         !std::all_of(out->regmap_digest.begin(), out->regmap_digest.end(), [](char c) { return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'); })))
        errs->push_back("record: regmapDigest is the sha256 of the regmap/common it was proven on, 64 lower-case hex digits");
    if (!doc.contains("verified") || !doc["verified"].is_boolean()) errs->push_back("record: verified is true or false");
    else out->verified = doc["verified"].get<bool>();
    if (doc.contains("markedLocally") && !doc["markedLocally"].is_boolean()) errs->push_back("record: markedLocally is true or false");
    else out->marked_locally = doc.value("markedLocally", false);
    if (doc.contains("provenBy") && !doc["provenBy"].is_string()) errs->push_back("record: provenBy is lab, mirror or carry");
    else out->proven_by = str(doc, "provenBy");
    const json layouts = doc.value("layouts", json::object());
    for (const auto& [k, v] : layouts.items()) {
        const std::string s = v.is_string() ? v.get<std::string>() : std::string();
        char* end = nullptr;
        const unsigned long h = s.rfind("0x", 0) == 0 ? std::strtoul(s.c_str() + 2, &end, 16) : 0;
        if (!end || *end || s.size() != 10) errs->push_back("record: layouts." + k + " is a hash \"0x<8 hex>\"");
        else out->layouts[k] = static_cast<uint32_t>(h);
    }
    const json rows = doc.value("rows", json::object());
    if (!rows.is_object()) errs->push_back("record: rows is an object of \"<registry>.<field>\": state");
    else for (const auto& [k, v] : rows.items()) {
        const std::string s = v.is_string() ? v.get<std::string>() : std::string();
        if (s == "ok") out->rows[k] = BuildRow::Ok;
        else if (s == "changed") out->rows[k] = BuildRow::Changed;
        else if (s == "unmapped") out->rows[k] = BuildRow::Unmapped;
        else if (s == "unproven") out->rows[k] = BuildRow::Unproven;
        else errs->push_back("record: rows." + k + " is ok, changed, unproven or unmapped");
    }
    const json reasons = doc.value("reasons", json::object());
    if (!reasons.is_object()) errs->push_back("record: reasons is an object of \"<registry>.<field>\": text");
    else
        for (const auto& [k, v] : reasons.items()) {
            if (v.is_string()) {
                std::string reason = v.get<std::string>();
                if (reason.size() > 400) {
                    size_t end = 400;
                    while (end && (static_cast<unsigned char>(reason[end]) & 0xc0) == 0x80) --end;
                    reason.resize(end); // never split a UTF-8 code point in the refusal/state JSON
                }
                out->reasons[k] = std::move(reason);
            } else errs->push_back("record: reasons." + k + " is text");
        }
    // dev.32 R2d: a raw map's unproven meaning ("<registry>.<field>": "unproven: <why>"), carried from regmap/common by the proof
    if (const json meaning = doc.value("meaning", json::object()); meaning.is_object())
        for (const auto& [k, v] : meaning.items())
            if (v.is_string()) out->meaning[k] = v.get<std::string>();
    const json a = doc.value("aliases", json::object());
    if (!a.is_object()) return errs->push_back("record: aliases is an object of renames, suffixes and removals"), false;
    for (const char* list : {"renames", "suffixes"}) {
        const json items = a.value(list, json::array());
        for (const json& x : items) {
            const std::string reg = str(x, "registry"), guid = str(x, "guid"), id = str(x, "id");
            if (reg.empty() || !is_hex_guid(guid) || !is_kiln_id(id) || id.rfind("game:", 0) != 0)
                errs->push_back(std::string("record: aliases.") + list + " rows are {registry, guid (lower case), id (game:...)}");
            else out->aliases.pinned[reg + "|" + guid] = id;
        }
    }
    const json removals = a.value("removals", json::array());
    for (const json& x : removals) {
        const std::string reg = str(x, "registry"), id = str(x, "id"), b = str(x, "removedIn");
        if (reg.empty() || !is_kiln_id(id) || b.empty()) errs->push_back("record: aliases.removals rows are {registry, id, removedIn}");
        else out->aliases.removed[reg + "|" + id] = b;
    }
    return errs->size() == before;
}

namespace {
bool read_json(const std::filesystem::path& p, json* out, std::vector<std::string>* errs) {
    std::ifstream f(p, std::ios::binary);
    if (!f) return errs->push_back(p.filename().string() + ": cannot be read"), false;
    std::stringstream ss;
    ss << f.rdbuf();
    *out = json::parse(ss.str(), nullptr, false);
    if (out->is_discarded()) return errs->push_back(p.filename().string() + ": not JSON"), false;
    return true;
}
}  // namespace

bool load_dir(const std::string& dir, const std::string& side, const std::string& exe_sha256, RegMap* out, std::vector<std::string>* errs) {
    *out = RegMap{};
    out->side = side, out->exe_sha256 = exe_sha256;
    namespace fs = std::filesystem;
    std::error_code ec;
    // dir is UTF-8 (kiln.content's paths): a path made from UTF-8 code units, so a game folder with letters outside the
    // ANSI code page opens on Windows too (a narrow fs::path reads the bytes in that code page there)
    const fs::path root(std::u8string(dir.begin(), dir.end()));
    std::vector<fs::path> files;
    for (const auto& e : fs::directory_iterator(root / "common", ec))
        if (e.is_regular_file() && e.path().extension() == ".json") files.push_back(e.path());
    if (ec) return errs->push_back(dir + "/common: " + ec.message()), false;
    std::sort(files.begin(), files.end());
    // the deployed mapping's digest (kilnctl regproof's regmapDigest): which mapping a record's proof holds for
    std::string digest_text;
    for (const fs::path& p : files) {
        std::ifstream f(p, std::ios::binary);
        std::stringstream ss;
        ss << f.rdbuf();
        const std::u8string name = p.filename().u8string();
        digest_text += std::string(name.begin(), name.end()) + "\n" + kiln::boot_gd::hex_of(kiln::boot_gd::sha256(ss.str())) + "\n";
    }
    out->common_digest = kiln::boot_gd::hex_of(kiln::boot_gd::sha256(digest_text));
    for (const fs::path& p : files) {
        const std::u8string file_name = p.filename().u8string();
        const std::string file(file_name.begin(), file_name.end());
        json doc;
        if (!read_json(p, &doc, errs)) {
            out->stray_common.push_back(file);
            continue;
        }
        RegistryMap m;
        if (!load_common(doc, &m, errs)) {
            out->stray_common.push_back(file);
            continue;
        }
        if (file != m.registry + ".json") out->stray_common.push_back(file);
        for (const std::string& broken : check_routing(m)) {
            errs->push_back(broken);
            const auto colon = broken.find(": ");
            const std::string field = broken.substr(m.registry.size() + 1, colon - m.registry.size() - 1);
            const auto it = m.rows.find(field);
            if (it != m.rows.end() && it->second.state == RowState::Mapped) {
                it->second.state = RowState::Unproven;
                it->second.reason = "Kiln's mapping breaks its own routing rule (" + broken.substr(colon + 2) + ")";
            }
        }
        if (p.stem().string() != m.registry) errs->push_back(p.filename().string() + ": the file of registry \"" + m.registry + "\" is " + m.registry + ".json");
        out->registries[m.registry] = std::move(m);
    }
    // The lore notes have no fields, so nothing of them is mapped or proven on a build: their entries are declared here and
    // not in regmap/common, whose digest every verified build record is bound to.
    if (!out->registries.count("lore")) {
        RegistryMap notes;
        if (load_common(json{{"regmap", 1}, {"registry", "lore"},
                             {"entries", {{"kind", "loreNotes"}, {"resourceType", "keen::JournalRegistryResource"}}}},
                        &notes, errs))
            out->registries["lore"] = std::move(notes);
    }
    // J1: Kiln's no-reader list (outside common/, so not in its digest); a bad file explains nothing and names why
    if (const fs::path nr = root / "notread.json"; fs::exists(nr, ec)) {
        json doc;
        if (read_json(nr, &doc, errs)) load_not_read(doc, &out->not_read, errs);
        for (auto it = out->not_read.begin(); it != out->not_read.end();) {
            const auto dot = it->first.find('.');
            const auto reg = out->registries.find(it->first.substr(0, dot));
            if (reg == out->registries.end() || !reg->second.rows.count(it->first.substr(dot + 1))) {
                errs->push_back("notread.json: " + it->first + " is not a row of regmap/common");
                it = out->not_read.erase(it);
            } else {
                ++it;
            }
        }
    }
    const fs::path rec = root / side / (exe_sha256 + ".json");
    if (fs::exists(rec, ec)) {
        json doc;
        if (read_json(rec, &doc, errs) && load_record(doc, &out->build, errs)) {
            out->has_build = true;
            if (out->build.side != side || out->build.exe_sha256 != exe_sha256) {
                errs->push_back(rec.filename().string() + ": the record is of another side or exe");
                out->has_build = false;
            }
        }
    }
    return true;
}

bool load_not_read(const json& doc, std::map<std::string, NotRead>* out, std::vector<std::string>* errs) {
    out->clear();
    if (!doc.is_object() || !doc.contains("notRead") || !doc["notRead"].is_number_integer() || doc["notRead"] != 1 ||
        !doc.contains("rows") || !doc["rows"].is_object())
        return errs->push_back("notread.json: a no-reader list has \"notRead\": 1 and \"rows\": {...}"), false;
    auto hex64 = [](const std::string& s) {
        return s.size() == 64 && std::all_of(s.begin(), s.end(), [](char c) { return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'); });
    };
    for (const auto& [q, row] : doc["rows"].items()) {
        const std::string where = "notread.json: " + q;
        const auto dot = q.find('.');
        // exact rows only: a pattern would classify a family whose members differ (perks.damage.*)
        if (dot == std::string::npos || dot == 0 || dot + 1 >= q.size() || q.find_first_of("*?") != std::string::npos) {
            errs->push_back(where + ": a row is one exact \"<registry>.<field>\", never a pattern");
            continue;
        }
        if (!row.is_object() || !row.contains("exes") || !row["exes"].is_array() || row["exes"].empty() ||
            !row.contains("evidence") || !row["evidence"].is_string() || row["evidence"].get<std::string>().empty()) {
            errs->push_back(where + ": a row has \"exes\": [<exe sha256>, ...] and a nonempty \"evidence\"");
            continue;
        }
        NotRead nr;
        nr.evidence = row["evidence"].get<std::string>();
        bool ok = true;
        for (const json& e : row["exes"]) {
            if (!e.is_string() || !hex64(e.get<std::string>())) ok = false;
            else nr.exes.push_back(e.get<std::string>());
        }
        if (!ok) {
            errs->push_back(where + ": every exe is a SHA-256 in 64 lower-case hex digits");
            continue;
        }
        (*out)[q] = std::move(nr);
    }
    return true;
}

bool RegMap::not_read_here(const std::string& registry, const std::string& field, std::string* evidence) const {
    const std::string q = registry + "." + field;
    const auto nr = not_read.find(q);
    if (nr == not_read.end() || std::find(nr->second.exes.begin(), nr->second.exes.end(), exe_sha256) == nr->second.exes.end()) return false;
    if (!verified() || common_digest.empty() || build.exe_sha256 != exe_sha256 || build.side != side) return false;
    const auto reg = registries.find(registry);
    if (reg == registries.end()) return false;
    const auto row = reg->second.rows.find(field);
    if (row == reg->second.rows.end() || row->second.state != RowState::Unproven) return false;
    const auto b = build.rows.find(q);
    if (b == build.rows.end() || b->second != BuildRow::Unproven) return false;
    if (evidence) *evidence = nr->second.evidence;
    return true;
}

std::string RegMap::row_reason(const std::string& registry, const std::string& field) const {
    if (!verified()) return {};
    const std::string q = registry + "." + field;
    const auto b = build.rows.find(q);
    if (b == build.rows.end()) return {};
    if (b->second != BuildRow::Ok) {
        const auto r = build.reasons.find(q);
        return r == build.reasons.end() ? std::string() : r->second;
    }
    const auto reg = registries.find(registry);
    if (reg == registries.end()) return {};
    const auto row = reg->second.rows.find(field);
    return row != reg->second.rows.end() && row->second.state == RowState::Unproven ? row->second.reason : std::string();
}

bool RegMap::field_never_read(const std::string& registry, const std::string& field) const {
    const auto reg = registries.find(registry);
    if (reg == registries.end()) return false;
    const auto row = reg->second.rows.find(field);
    return row != reg->second.rows.end() && row->second.state == RowState::Mapped && row->second.read == Read::Never;
}

int record_rank(const BuildRecord& r, const std::string& common_digest, bool from_pack) {
    if (!r.verified) return 0;
    if (!from_pack && r.marked_locally && r.proven_by != "carry") return 3;
    if (r.regmap_digest != common_digest) return 0;
    if (r.proven_by == "carry") return 1;
    if (r.proven_by.empty() || r.proven_by == "lab" || r.proven_by == "mirror") return 2;
    return from_pack ? 0 : 2;
}

bool load_dir(const std::string& dir, const std::string& side, const std::string& exe_sha256, const std::string& pack_dir, RegMap* out,
              std::vector<std::string>* errs) {
    if (!load_dir(dir, side, exe_sha256, out, errs)) return false;
    if (pack_dir.empty()) return true;
    namespace fs = std::filesystem;
    std::error_code ec;
    const std::string rel = side + "/" + exe_sha256 + ".json";
    const fs::path rec = fs::path(std::u8string(pack_dir.begin(), pack_dir.end())) / side / (exe_sha256 + ".json");
    if (!fs::exists(rec, ec)) return true;
    static const char* const kRank[] = {"proven by nothing", "carried (reads only)", "proven by a lab", "proven by a lab on this server"};
    json doc;
    BuildRecord pack;
    std::vector<std::string> pack_errs;
    const bool reads = read_json(rec, &doc, &pack_errs) && load_record(doc, &pack, &pack_errs) && pack_errs.empty() &&
                       pack.side == side && pack.exe_sha256 == exe_sha256;
    if (!reads) {
        errs->push_back("build pack: its regmap record " + rel + " is kept aside, not applied: it does not read as a record of this exe" +
                        (pack_errs.empty() ? std::string() : " (" + pack_errs.front() + ")"));
        return true;
    }
    pack.marked_locally = false;  // proven elsewhere, whatever it says (the core does not choose a pack that says so)
    const int theirs = std::min(record_rank(pack, out->common_digest, true), 2);
    const int ours = out->has_build ? record_rank(out->build, out->common_digest, false) : 0;
    if (theirs < ours || theirs == 0) {
        errs->push_back("build pack: its regmap record of this exe (" + std::string(kRank[theirs]) + ") is kept aside, not applied: the one in kiln/regmap is " +
                        kRank[ours]);
        return true;
    }
    out->build = std::move(pack);
    out->has_build = true;
    errs->push_back("build pack: its regmap record of this exe (" + std::string(kRank[theirs]) + ") is used" +
                    ", the same as or better than the one in kiln/regmap (" + kRank[ours] + ")");
    return true;
}

Mapping RegMap::mapping(const std::string& registry, const std::string& field, std::string* reason) const {
    static const char* const kNotApplied = "; this edit was not applied";
    const std::string q = registry + "." + field;
    const std::string build_name = has_build && !build.game_build.empty() ? "game build " + build.game_build
                                                                          : "this game build (" + side + " exe " + exe_sha256.substr(0, 8) + ")";
    const auto reg = registries.find(registry);
    const auto available = [&](const std::string& s) { return side.empty() || s == "both" || s == side; };
    const gen::Field* spec = schema_field(registry, field);
    const std::string field_side = !spec || spec->side == gen::Side::Both ? "both" : spec->side == gen::Side::Client ? "client" : "server";
    bool source_here = reg == registries.end() || available(reg->second.entries.side);
    if (source_here && reg != registries.end() && reg->second.entries.kind == EntryKind::Arrays) {
        source_here = std::any_of(reg->second.entries.sources.begin(), reg->second.entries.sources.end(),
                                  [&](const EntrySource& s) { return available(s.side); });
    }
    if (!source_here || !available(field_side)) {
        *reason = "Unavailable: " + q + " is not available on the " + side + " process (source or field is " +
                  (!available(field_side) ? field_side : reg->second.entries.side != "both" ? reg->second.entries.side
                                                        : side == "server" ? "client" : "server") + " only)" + kNotApplied;
        return Mapping::Unmapped;
    }
    const Row* row = nullptr;
    if (reg != registries.end()) {
        const auto it = reg->second.rows.find(field);
        if (it != reg->second.rows.end()) row = &it->second;
    }
    if (!row || row->state == RowState::Unmapped) {
        *reason = "Unmapped: " + q + " is not mapped for " + build_name + " yet (a Kiln update is needed" +
                  (row && !row->reason.empty() ? ": " + row->reason : std::string()) + ")" + kNotApplied;
        return Mapping::Unmapped;
    }
    if (!has_build || !build.verified) {
        *reason = "Unproven: " + q + " is not proven for " + build_name + " (no verified regmap record for it yet; a Kiln update is needed)" + kNotApplied;
        return Mapping::Unproven;
    }
    if (build.regmap_digest != common_digest) {
        // the record's proof holds for the mapping it was proven on, not for an edited one (review2 S1); the advice fits
        // why they differ (review3 S4)
        std::string why = "regmap/common differs from the one this build's record was proven on";
        if (!stray_common.empty()) {
            why += ", because it holds files Kiln did not install: ";
            for (size_t i = 0; i < stray_common.size() && i < 3; ++i) why += (i ? ", " : "") + stray_common[i];
            if (stray_common.size() > 3) why += " and " + std::to_string(stray_common.size() - 3) + " more";
            why += "; remove them, or repair or reinstall Kiln";
        } else if (build.marked_locally) {
            why = "regmap/common differs from the one this server's own record was proven on; run kilnctl regproof for this server again";
        } else {
            why += "; a Kiln update is needed";
        }
        *reason = "Unproven: " + q + " is not proven for " + build_name + " (" + why + ")" + kNotApplied;
        return Mapping::Unproven;
    }
    const auto b = build.rows.find(q);
    if (b != build.rows.end() && b->second == BuildRow::Unproven) {
        const auto r = build.reasons.find(q);
        *reason = "Unproven: " + q + " is not proven for " + build_name + " (" +
                  (r != build.reasons.end() && !r->second.empty() ? r->second : std::string("no lab evidence on this build")) + ")" + kNotApplied;
        return Mapping::Unproven;
    }
    if (b == build.rows.end() || b->second != BuildRow::Ok) {
        // a record may say why this build has no place for the field (the game moved or dropped it): no Kiln update can map that
        const std::string why = row_reason(registry, field);
        *reason = "Unmapped: " + q + " is not mapped for " + build_name + (why.empty() ? std::string(" yet (a Kiln update is needed)") : " (" + why + ")") +
                  kNotApplied;
        return Mapping::Unmapped;
    }
    if (row->state == RowState::Unproven) {
        *reason = "Unproven: " + q + " is not proven for " + build_name + " (" + row->reason + ")" + kNotApplied;
        return Mapping::Unproven;
    }
    reason->clear();
    return Mapping::Mapped;
}

std::vector<std::string> check_routing(const RegistryMap& m) {
    std::vector<std::string> out;
    for (const auto& [field, row] : m.rows) {
        const std::string q = m.registry + "." + field;
        const gen::Field* f = schema_field(m.registry, field);
        if (!f) { out.push_back(q + ": the schema has no such field"); continue; }
        if (row.state == RowState::Unmapped) continue;
        const std::string field_side = f->side == gen::Side::Both ? "both" : f->side == gen::Side::Client ? "client" : "server";
        const std::string joined = f->joined_client;
        if ((joined == "localOnly" && field_side != "client") ||
            (field_side == "client" && joined != "localOnly" && joined != "unknown") ||
            (field_side == "server" && joined != "serverOnly" && joined != "unknown"))
            out.push_back(q + ": side " + field_side + " contradicts joinedClient " + joined);
        const auto check_source = [&](const EntrySource& s) {
            if (s.side != "both" && field_side != "both" && s.side != field_side)
                out.push_back(q + ": side " + field_side + " has no available source on entries side " + s.side);
        };
        check_source(m.entries);
        for (const EntrySource& s : m.entries.sources) check_source(s);
        const int applies = f->applies == gen::Applies::Now ? 0 : f->applies == gen::Applies::WorldLoad ? 1 : 2;
        const bool overlay = is_live_overlay(row) && row.backend == Backend::Boot && row.conv == "hasComponent" &&
                             live_overlay_row(m.registry, field, row.live);
        if (row.read == Read::Unknown) {
            if (row.state != RowState::Unproven) out.push_back(q + ": the game's read time is not traced: the row is unproven until it is");
            if (applies == 0) out.push_back(q + ": the game's read time is not traced: the schema ships the cautious applies (worldLoad or restart), not now");
        } else if (row.read == Read::Never) {
            if (row.backend == Backend::Hook) out.push_back(q + ": a hook row's read time is now, worldLoad or restart");
        } else {
            const int read = row.read == Read::Now ? 0 : row.read == Read::WorldLoad ? 1 : 2;
            // a live overlay's row: its own read is the template's at the start; the overlay applies a later value now
            if (read > applies && !overlay)
                out.push_back(q + ": the schema promises it applies " + (applies == 0 ? "now" : "at world load") + " but the game reads it at " +
                              read_name(row.read) + " only");
        }
        // the one exception (regmap.h kLiveOverlays): a boot row with a live overlay serves a now field, its start value in the
        // join as before, a later value through the overlay; it needs no joinedClient restart
        if (!f->read_only) {
            const bool in_join = (row.backend == Backend::Boot || row.backend == Backend::Hook) && row.client_needs;
            const bool personal = field_side == "client" && joined == "localOnly";
            if (in_join && joined != "restart" && !personal && !overlay)
                out.push_back(q + ": a shared client-needed boot value needs joinedClient restart");
            if (joined == "restart" && !in_join)
                out.push_back(q + ": joinedClient restart needs a boot or hook row with clientNeeds");
        }
        if (f->read_only) {
            if (row.backend != Backend::None) out.push_back(q + ": a read-only field has no back-end (backend none)");
            continue;
        }
        if (row.backend == Backend::Boot && applies != 2 && !overlay)
            out.push_back(q + ": a boot back-end write acts only after a restart, the schema says otherwise");
        if (row.backend == Backend::Hook && applies != 2) out.push_back(q + ": a hook takes its value at start, the schema says otherwise");
        if (row.backend == Backend::Live && applies == 2) out.push_back(q + ": a restart field goes through the boot back-end (before the game reads it)");
        if (row.backend == Backend::None) out.push_back(q + ": a writable field needs a back-end (live or boot)");
    }
    return out;
}

uint32_t element_num(const uint8_t guid[16], uint32_t key) { return kc::registry::element_num(guid, key); }

std::string element_name(const EntrySource& source, uint32_t key, const std::string& guid_text) {
    std::string out;
    const std::string& p = source.unnamed;
    for (size_t i = 0; i < p.size(); ++i) {
        char buf[16];
        if (p.compare(i, 4, "%08x") == 0) {
            std::snprintf(buf, sizeof buf, "%08x", static_cast<unsigned>(key));
            out += buf, i += 3;
        } else if (p.compare(i, 4, "%.8s") == 0) {
            out += lower(guid_text).substr(0, 8), i += 3;
        } else {
            out += p[i];
        }
    }
    return out;
}

std::vector<std::string> assign_ids(const std::string& registry, const EntrySource& src, const Aliases& aliases,
                                    const std::vector<GameEntry>& entries, const std::map<uint32_t, std::string>* by_item_id,
                                    std::vector<std::string>* notes, const std::map<std::string, std::string>* by_key_guid) {
    std::vector<std::string> ids(entries.size());
    std::set<std::string> taken;
    const std::string prefix = registry + "|";
    for (const auto& [key, build] : aliases.removed)  // a removed entry's id is never given again
        if (key.compare(0, prefix.size(), prefix) == 0) taken.insert(key.substr(prefix.size()));
    // pinned ids hold first, whatever the order
    for (size_t i = 0; i < entries.size(); ++i) {
        const auto it = aliases.pinned.find(prefix + lower(entries[i].guid));
        if (it != aliases.pinned.end()) ids[i] = it->second, taken.insert(it->second);
    }
    const auto suffixed = [&](const std::string& base, std::string hex) {
        std::string id = base;
        if (hex.empty()) hex = "00000000";
        for (size_t n = 8; taken.count(id) && n <= std::max<size_t>(hex.size(), 8) + 4; n += 4)
            id = base + "~" + hex.substr(0, std::min(n, hex.size()));
        return id;
    };
    for (size_t i = 0; i < entries.size(); ++i) {
        if (!ids[i].empty()) continue;
        const GameEntry& e = entries[i];
        std::string hex;
        for (char c : lower(e.guid))
            if (c != '-') hex += c;
        if (hex.empty()) {
            char buf[16];
            std::snprintf(buf, sizeof buf, "%08x", static_cast<unsigned>(e.id));
            hex = buf;
        }
        if (!src.key.empty()) {  // the keyed registry's id: by GUID (creatures: their template), else by 32-bit id (loot: its item)
            const std::string* keyed = nullptr;
            if (by_key_guid && !e.guid.empty())
                if (const auto it = by_key_guid->find(lower(e.guid)); it != by_key_guid->end()) keyed = &it->second;
            const uint32_t item = src.key_member.empty() ? e.id : e.key;  // loot: its own id; stations: the item that builds it
            if (!keyed && by_item_id && (src.key_member.empty() || item))   // no item: the name rules
                if (const auto it = by_item_id->find(item); it != by_item_id->end()) keyed = &it->second;
            if (keyed) {
                std::string id = *keyed;
                if (taken.count(id)) {
                    if (notes) notes->push_back(registry + ": a second entry for " + id + " (" + hex + ") gets a suffix");
                    id = suffixed(*keyed, hex);
                }
                taken.insert(id);
                ids[i] = id;
                continue;
            }
        }
        std::string raw;
        if (!src.name_from.empty()) {
            std::vector<std::string> by;
            for (const std::string& t : e.named_by) by.push_back(lower(t));
            std::sort(by.begin(), by.end());
            if (!by.empty()) raw = by.front();
        } else {
            raw = lower(e.name);
        }
        std::string name;
        for (char c : raw) name += id_char(c) ? c : '_';
        if (name != raw && notes) notes->push_back(registry + ": \"" + raw + "\" is outside the id grammar: " + name + " (" + hex + ", pinned by the record)");
        if (name.empty()) {
            char buf[64] = {};
            if (src.unnamed.find("%08x") != std::string::npos) std::snprintf(buf, sizeof buf, src.unnamed.c_str(), static_cast<unsigned>(e.id));
            else if (src.unnamed.find("%.8s") != std::string::npos) std::snprintf(buf, sizeof buf, src.unnamed.c_str(), hex.c_str());
            else if (!src.unnamed.empty() && src.unnamed.find('%') == std::string::npos) std::snprintf(buf, sizeof buf, "%s", src.unnamed.c_str());
            else std::snprintf(buf, sizeof buf, "entry_%08x", static_cast<unsigned>(e.id));
            name = buf;
        }
        std::string id = suffixed("game:" + name, hex);
        if (!is_kiln_id(id)) {
            if (notes) notes->push_back(registry + ": \"" + id + "\" is not a Kiln id: game:entry_" + hex.substr(0, 8) + " instead");
            id = suffixed("game:entry_" + hex.substr(0, 8), hex);
        }
        taken.insert(id);
        ids[i] = id;
    }
    return ids;
}

}  // namespace kc::registry::map
