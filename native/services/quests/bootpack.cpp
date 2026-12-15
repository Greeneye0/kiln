// SPDX-License-Identifier: MIT
#include "bootpack.h"
#include "bodypack.h"

#include <algorithm>
#include <cstring>
#include <map>
#include <set>
#include <stdexcept>
#include <tuple>

namespace kiln::qb::bootpack {
namespace {
struct Key {
    Guid guid{};
    uint32_t type = 0;
    bool operator<(const Key& other) const {
        const int order = std::memcmp(guid.b, other.guid.b, sizeof guid.b);
        return order < 0 || (order == 0 && type < other.type);
    }
};

uint64_t fingerprint(const uint8_t* data, size_t size) {
    uint64_t hash = 0xcbf29ce484222325ull;
    for (size_t i = 0; i < size; ++i) hash = (hash ^ data[i]) * 0x100000001b3ull;
    return hash;
}
struct Captured : Before { Bytes bytes; };  // private compile snapshot only; released after this mod's preparation

bool same_bytes(const Before& a, const Before& b) {
    return a.present == b.present && (!a.present || (a.size == b.size && a.fingerprint == b.fingerprint));
}
bool current_matches(const Before& before, const GameData& game) {
    const uint8_t* data = nullptr;
    size_t size = 0;
    const bool present = game.read(before.guid, before.type, &data, &size);
    return present == before.present && (!present || (size == before.size &&
        (!size || (data && fingerprint(data, size) == before.fingerprint))));
}

std::vector<Resource> resources(const PackOut& pack) {
    std::vector<Resource> out;
    for (const auto& [guid, type, bytes, name] : {
             std::tuple{kGuidKnowledge, kTypeKnowledge, &pack.res_knowledge, "GameKnowledgeResource"},
             std::tuple{kGuidJournal, kTypeJournal, &pack.res_journal, "JournalRegistryResource"},
             std::tuple{kGuidNpcs, kTypeNpcs, &pack.res_npcs, "NpcCollection"},
             std::tuple{kGuidItemKnowledge, kTypeItemKnowledge, &pack.res_items, "ItemKnowledgeResource"}}) {
        if (bytes->empty()) continue;
        Guid key{};
        if (!parse_guid(guid, &key)) throw std::logic_error("invalid shared-table key");
        out.push_back({key, type, false, bytes, name});
    }
    for (const auto& item : pack.templates) out.push_back({item.guid, kTypeTemplate, item.is_new, &item.data, item.name});
    for (const auto& item : pack.resources) out.push_back({item.guid, item.type, true, &item.data, item.name});  // 16f S4 clones
    return out;
}

// The new resources an admitted body publishes (kiln.assets entries, types by name or 0x hash).
bool body_keys(const ojson& assets, std::vector<Key>* out, std::string* why) {
    for (const auto& entry : assets.value("entries", ojson::array())) {
        if (!entry.is_object() || entry.value("kind", "") != "resource") continue;
        Key key;
        const std::string type = entry.value("type", "");
        if (!parse_guid(entry.value("guid", ""), &key.guid) || type.empty()) { *why = "an admitted body resource has no key"; return false; }
        if (type.rfind("0x", 0) == 0) {  // review3 N8: at most 8 hex digits, the same key on every platform (never stoul's long)
            const std::string digits = type.substr(2);
            if (digits.empty() || digits.size() > 8 || digits.find_first_not_of("0123456789abcdefABCDEF") != std::string::npos) {
                *why = "an admitted body resource's type " + type + " is not a 32-bit 0x hash";
                return false;
            }
            key.type = static_cast<uint32_t>(std::stoul(digits, nullptr, 16));
        } else {
            key.type = fnv1a(type.data(), type.size());
        }
        out->push_back(key);
    }
    return true;
}

// Each NPC of the mod's documents with a body object: (document NPC id, the body).
template <class F> void each_body(const ModInput& mod, F f) {
    for (const auto& document : mod.documents) {
        if (!document.is_object() || !document.contains("npcs") || !document["npcs"].is_object()) continue;
        for (const auto& [id, npc] : document["npcs"].items())
            if (npc.is_object() && npc.contains("body") && npc["body"].is_object()) f(id, npc);
    }
}

void unique_ids(std::vector<uint32_t>* ids) {
    std::sort(ids->begin(), ids->end());
    ids->erase(std::unique(ids->begin(), ids->end()), ids->end());
}
}  // namespace

bool withdraw(const Applied& applied, const Backend& backend, std::string* why) {
    try {
        if (!backend.rollback(applied.owner, why)) return false;
        for (const auto& before : applied.before)
            if (!current_matches(before, backend.game)) {
                *why = "rollback did not restore the effective resource before-image (type " + std::to_string(before.type) + ")";
                return false;
            }
        return true;
    } catch (const std::exception& error) {
        *why = std::string("rollback threw: ") + error.what();
        return false;
    } catch (...) {
        *why = "rollback raised an unknown exception";
        return false;
    }
}

std::string body_closure(const ojson& body) {
    const std::string bindings = body.contains("bindings") ? body["bindings"].dump() : "[]";
    return sha256_hex("16f-body-v1:fisher:" + body.value("closure", "") + ":" + sha256_hex(bindings) + ":" + body.value("model", "") + ":" +
                      body.value("graph", "") + ":" + (body.contains("size") ? body["size"].dump() : ""));
}

Result build(const std::vector<ModInput>& mods, const Backend& backend) {
    static uint64_t builds = 0;
    Result out;
    out.generation = ++builds;
    std::map<std::string, ModInput> admitted_inputs;  // committed authored-body mods: their admitted documents
    ojson manifest_mods = ojson::array();
    std::set<std::string> failed;
    Guid knowledge_guid{};
    parse_guid(kGuidKnowledge, &knowledge_guid);
    Before last_knowledge;
    size_t knowledge_prefix = 0;
    const auto refuse = [&](const std::string& mod, const std::string& why) {
        const std::string text = "bootpack:" + mod + ": " + why;
        out.errors.push_back(text);
        failed.insert(mod);
        manifest_mods.push_back({{"id", mod}, {"ok", false}, {"errors", {text}}});
    };
    const auto stop = [&](const std::string& mod, const std::string& why, bool roster = false) {
        out.stopped = true;
        out.roster_refused = roster;
        out.reason = "bootpack:" + mod + ": " + why;
        out.stopped_mods = {mod};
    };

    // Profiles already have dependency order. This also orders required native dependencies in legacy drop-ins.
    std::map<std::string, size_t> by_id;
    for (size_t i = 0; i < mods.size(); ++i) by_id.emplace(mods[i].id, i);
    std::vector<unsigned> state(mods.size());
    std::vector<size_t> order, path;
    std::set<size_t> cycles;
    std::function<void(size_t)> visit = [&](size_t at) {
        if (state[at] == 2) return;
        if (state[at] == 1) {
            auto start = std::find(path.begin(), path.end(), at);
            cycles.insert(start, path.end());
            return;
        }
        state[at] = 1;
        path.push_back(at);
        for (const auto& dependency : mods[at].required_mods)
            if (auto found = by_id.find(dependency); found != by_id.end()) visit(found->second);
        path.pop_back();
        state[at] = 2;
        order.push_back(at);
    };
    for (size_t i = 0; i < mods.size(); ++i) visit(i);

    // One mod's layer, or the last layer (the mods' recipes' knowledge, auto_layer): compiled against the effective resources,
    // published under its own owner, withdrawn whole when any part is refused.
    const auto layer = [&](const ModInput& mod) {
        // the recipes' layer is no mod's content: what would refuse or stop a mod is a warning (the recipes and the
        // items keep their "new" marks), but for a rollback that did not restore the resources, which stops as for any mod
        const auto refuse_layer = [&](const std::string& id, const std::string& why) {
            if (mod.auto_layer)
                out.warnings.push_back("bootpack:" + id + ": " + why + " (the mods' recipes and items keep their \"new\" marks)");
            else refuse(id, why);
        };
        const auto stop_layer = [&](const std::string& id, const std::string& why, bool roster = false) {
            if (mod.auto_layer) refuse_layer(id, why);
            else stop(id, why, roster);
        };
        try {
            std::string dependency_failure;
            for (const auto& dependency : mod.required_mods)
                if (failed.count(dependency)) { dependency_failure = dependency; break; }
            if (!dependency_failure.empty()) { refuse(mod.id, "required dependency " + dependency_failure + " did not commit"); return; }
            // An authored body is admitted once, before compilation, against this machine's cook of the mod; a refusal
            // publishes nothing of the mod. The admitted copy (cooked ids in its NPC bodies) is what compiles.
            ModInput admitted;
            ojson body_assets;
            const ModInput* input = &mod;
            if (mod.authored_body && (!backend.admit_body || !backend.put_body)) {
                refuse(mod.id, "authored roster-body lowering is not installed; no part of this native pack was published");
                return;
            }
            if (!mod.body_refusal.empty()) { refuse(mod.id, mod.body_refusal); return; }
            if (mod.authored_body) {
                admitted = mod;
                std::string why;
                bool ok = false;
                try { ok = backend.admit_body(&admitted, &body_assets, &why); }
                catch (const std::exception& error) { why = std::string("body admission failed: ") + error.what(); }
                if (!ok) { refuse(mod.id, why.empty() ? "authored body admission refused the mod" : why); return; }
                input = &admitted;
            }

            for (int attempt = 0; attempt != 2; ++attempt) {
                std::map<Key, Captured> reads;
                GameData snapshot = backend.game;
                snapshot.read = [&](const Guid& guid, uint32_t type, const uint8_t** data, size_t* size) {
                    auto [it, fresh] = reads.try_emplace(Key{guid, type});
                    auto& captured = it->second;
                    if (fresh) {
                        captured.guid = guid; captured.type = type;
                        const uint8_t* bytes = nullptr;
                        size_t count = 0;
                        captured.present = backend.game.read(guid, type, &bytes, &count);
                        if (captured.present && count) {
                            if (!bytes) throw std::runtime_error("a resource read returned null bytes");
                            captured.bytes.assign(bytes, bytes + count);
                        }
                        captured.size = captured.bytes.size();
                        captured.fingerprint = fingerprint(captured.bytes.data(), captured.bytes.size());
                    }
                    *data = captured.bytes.data(); *size = captured.bytes.size();
                    return captured.present;
                };
                PackOut pack;
                try { pack = compile_pack({*input}, snapshot, false); }
                catch (const std::exception& error) { stop_layer(mod.id, std::string("native compilation failed: ") + error.what()); break; }
                out.warnings.insert(out.warnings.end(), pack.warnings.begin(), pack.warnings.end());
                if (pack.roster_refused) { stop_layer(mod.id, pack.roster_refusal, true); break; }
                if (!pack.shared_failure.empty()) { stop_layer(mod.id, pack.shared_failure); break; }
                if (pack.manifest.contains("failed")) { refuse_layer(mod.id, pack.manifest["failed"].get<std::string>()); break; }
                if (!pack.ok || !pack.errors.empty()) {
                    refuse_layer(mod.id, pack.errors.empty() ? "native compilation refused the mod" : pack.errors.front());
                    break;
                }
                if (!pack.any) {
                    for (const auto& entry : pack.manifest.value("mods", ojson::array())) manifest_mods.push_back(entry);
                    break;
                }

                std::vector<Resource> wanted;
                std::string refusal;
                size_t next_knowledge_prefix = pack.knowledge_source_size;
                try {
                    if (pack.knowledge_source_size) {
                        const auto& source = reads.at(Key{knowledge_guid, kTypeKnowledge});
                        // Trim only our own known tail. An unrelated writer's different effective blob starts a new
                        // retained prefix, including its unknown fields and appended data.
                        if (last_knowledge.present && same_bytes(source, last_knowledge)) {
                            next_knowledge_prefix = knowledge_prefix;
                            if (!compact_knowledge(&pack.res_knowledge, knowledge_prefix, &refusal))
                                refusal = "knowledge compaction failed: " + refusal;
                        }
                    }
                    wanted = resources(pack);
                    // An admitted body's resources are new keys: present now means another writer has them. Reading
                    // them through the snapshot also records them as absent before-images, so a rollback is checked
                    // to take them away again (withdraw).
                    std::vector<Key> keys;
                    if (mod.authored_body && !body_keys(body_assets, &keys, &refusal)) keys.clear();
                    for (const auto& key : keys) {
                        const uint8_t* bytes = nullptr;
                        size_t count = 0;
                        if (snapshot.read(key.guid, key.type, &bytes, &count)) { refusal = "body resource " + guid_text(key.guid) + ": new key already exists"; break; }
                    }
                    // Capture every overwritten key, not only the keys the compiler happened to read. New keys must be absent.
                    for (const auto& resource : wanted) {
                        const uint8_t* bytes = nullptr;
                        size_t count = 0;
                        const bool present = snapshot.read(resource.guid, resource.type, &bytes, &count);
                        if (resource.is_new == present) {
                            refusal = resource.name + (resource.is_new ? ": new key already exists" : ": override key is missing");
                            break;
                        }
                    }
                } catch (const std::exception& error) { refusal = std::string("preflight failed: ") + error.what(); }
                if (!refusal.empty()) { refuse_layer(mod.id, refusal); break; }
                bool changed = false;
                for (const auto& [key, before] : reads) changed |= !current_matches(before, backend.game);
                if (changed) {
                    if (attempt == 0) continue;
                    refuse_layer(mod.id, "effective resources changed twice during native preparation");
                    break;
                }
                Applied applied{mod.id, 0, {}};
                try { applied.owner = backend.owner(mod.id); }
                catch (const std::exception& error) { stop_layer(mod.id, std::string("process owner creation failed: ") + error.what()); break; }
                if (!applied.owner) { stop_layer(mod.id, "could not create its process-lifetime owner"); break; }
                for (const auto& [key, before] : reads) applied.before.push_back(before);
                bool began = false;
                try {
                    began = backend.begin(applied.owner, mod.id, &refusal);
                    if (began) {
                        if (mod.authored_body && !backend.put_body(applied.owner, *input, body_assets, &refusal) && refusal.empty())
                            refusal = "the authored body's cooked resources were refused";
                        if (refusal.empty()) for (const auto& resource : wanted)
                            if (!backend.put(applied.owner, resource, &refusal)) { if (refusal.empty()) refusal = resource.name + ": resource refused"; break; }
                        if (refusal.empty()) for (const auto& item : pack.content_items)
                            if (!backend.define(applied.owner, true, item, &refusal)) { if (refusal.empty()) refusal = "item definition refused"; break; }
                        if (refusal.empty()) for (const auto& recipe : pack.content_recipes)
                            if (!backend.define(applied.owner, false, recipe, &refusal)) { if (refusal.empty()) refusal = "recipe definition refused"; break; }
                        if (refusal.empty()) for (const auto& text : pack.texts)
                            if (!backend.text(applied.owner, text, &refusal)) { if (refusal.empty()) refusal = "text write refused"; break; }
                        if (refusal.empty() && !backend.finish(applied.owner, &refusal) && refusal.empty()) refusal = "content finish refused the pack";
                    } else if (refusal.empty()) refusal = "content prepare refused the pack";
                } catch (const std::exception& error) { refusal = std::string("publication failed: ") + error.what(); }
                catch (...) { refusal = "publication raised an unknown exception"; }
                if (!refusal.empty()) {
                    std::string rollback_reason;
                    if (!withdraw(applied, backend, &rollback_reason)) {
                        stop(mod.id, "rollback invariant failed after " + refusal + ": " + rollback_reason);
                        break;
                    }
                    refuse_layer(mod.id, refusal);
                    break;
                }
                if (pack.knowledge_source_size) {
                    knowledge_prefix = next_knowledge_prefix;
                    last_knowledge = {knowledge_guid, kTypeKnowledge, true, pack.res_knowledge.size(),
                        fingerprint(pack.res_knowledge.data(), pack.res_knowledge.size())};
                }
                out.applied.push_back(std::move(applied));
                if (mod.authored_body) admitted_inputs[mod.id] = *input;
                if (mod.auto_layer) {
                    out.manifest["autoKnowledge"] = pack.manifest.value("autoKnowledge", ojson::object());
                    if (pack.manifest.contains("autoItemKnowledge")) out.manifest["autoItemKnowledge"] = pack.manifest["autoItemKnowledge"];
                    out.knowledge += pack.knowledge.size();
                    out.item_rows += pack.manifest.value("autoItemKnowledge", ojson::object()).value("rows", size_t{0});
                    break;
                }
                out.manifest = pack.manifest;
                for (const auto& entry : pack.manifest.value("mods", ojson::array())) manifest_mods.push_back(entry);
                if (!pack.roster_kiln_ids.empty() && out.roster_kiln_ids.empty()) out.roster_boot_ids = pack.roster_boot_ids;
                out.roster_kiln_ids.insert(out.roster_kiln_ids.end(), pack.roster_kiln_ids.begin(), pack.roster_kiln_ids.end());
                out.knowledge += pack.knowledge.size(); out.quests += pack.quests.size(); out.npcs += pack.npcs.size();
                out.templates += pack.templates.size(); out.texts += pack.texts.size();
                break;
            }
        } catch (const std::exception& error) {
            stop_layer(mod.id, std::string("native preparation failed: ") + error.what());
        } catch (...) {
            stop_layer(mod.id, "native preparation raised an unknown exception");
        }
    };
    for (size_t index : order) {
        if (cycles.count(index)) refuse(mods[index].id, "required native dependency cycle");
        else layer(mods[index]);
        if (out.stopped) break;
    }
    // the last layer: the mods' recipes (since 0.2.0-dev.32.3), their items' objects (since 0.2.0-dev.33.4) and rows (since
    // 0.2.0-dev.32.36), on the table every mod's own knowledge is in
    if (!out.stopped) {
        const ModInput last = auto_layer_input(mods);
        if (!last.auto_sets.empty() || !last.auto_items.empty()) layer(last);
    }
    unique_ids(&out.roster_kiln_ids);
    // 16f S5: the status of every authored body this build saw, for NpcBodies.Status and the join handshake
    for (const auto& mod : mods) {
        for (const auto& skipped : mod.skipped_bodies)
            out.bodies.push_back({{"mod", mod.id}, {"npc", skipped.npc}, {"key", skipped.key}, {"state", "failed"}, {"reason", skipped.reason},
                                  {"template", ""}, {"model", ""}, {"graph", ""}, {"closure", ""}, {"generation", out.generation}});
        if (!mod.authored_body) continue;
        if (const auto found = admitted_inputs.find(mod.id); found != admitted_inputs.end()) {
            each_body(found->second, [&](const std::string& id, const ojson& npc) {
                const ojson& body = npc["body"];
                const ojson clone = npc.value("clone", ojson());
                const std::string tpl = clone.is_object() && clone.contains("guid") && clone["guid"].is_string() ? clone["guid"].get<std::string>()
                                                                                                                 : guid_text(derive_guid(mod.id, "npc", id));
                out.bodies.push_back({{"mod", mod.id}, {"npc", body.value("block", id)}, {"key", id}, {"state", "ready"}, {"reason", ""},
                                      {"template", tpl}, {"model", body.value("model", "")}, {"graph", body.value("graph", "")},
                                      {"closure", body_closure(body)}, {"generation", out.generation}});
            });
            continue;
        }
        std::string reason;
        for (const auto& error : out.errors)
            if (error.rfind("bootpack:" + mod.id + ": ", 0) == 0) { reason = error; break; }
        if (reason.empty()) reason = out.stopped ? out.reason : "bootpack:" + mod.id + ": not built";
        each_body(mod, [&](const std::string& id, const ojson& npc) {
            const ojson& body = npc["body"];
            out.bodies.push_back({{"mod", mod.id}, {"npc", body.value("block", id)}, {"key", id}, {"state", "failed"}, {"reason", reason},
                                  {"template", ""}, {"model", ""}, {"graph", ""}, {"closure", ""}, {"generation", out.generation}});
        });
        for (const auto& name : mod.refused_bodies)  // left out at collection (another chassis): Status says why, not NoDefinition
            out.bodies.push_back({{"mod", mod.id}, {"npc", name}, {"key", name}, {"state", "failed"}, {"reason", reason},
                                  {"template", ""}, {"model", ""}, {"graph", ""}, {"closure", ""}, {"generation", out.generation}});
    }
    out.manifest["bodies"] = out.bodies;
    out.manifest["mods"] = std::move(manifest_mods);
    out.manifest["errors"] = out.errors;
    out.manifest["bootpack"] = {{"mode", "per-mod-rollback"}, {"committed", out.applied.size()}};
    if (out.stopped) out.manifest["failed"] = out.reason;
    return out;
}
}  // namespace kiln::qb::bootpack
