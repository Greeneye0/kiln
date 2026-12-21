// SPDX-License-Identifier: MIT
// kiln.assets as the Gate's asset registry binder (gate_binder.cpp, DESIGN 6.1): the real Gate core (gate_core.cpp) behind a
// kiln.internal.gate table, the real store and registry (store.cpp, registry.cpp), the game faked as test_store.cpp fakes it.
// The assets kind registers (LAYERED, the asset space); a Gate write of override is the writing mod's layer (a file of its own
// assets folder, or another asset of the same kind), read back through the Gate and in the registry's report with its owner;
// a file of another mod's folder is refused; removing the mod takes the layer off; a run-time writer's loaded scalar is
// journaled as its one-time write and put back (off the world thread) when it is removed. No game, no Wine.
#define main store_test_main
#include "test_store.cpp"
#undef main

#include <memory>

#include "../../content/include/kiln_resource_rules.h"
#include "gate_test_support.h"
#include "services/kiln_registry.h"
#include "nlohmann/json.hpp"
#include "registry.h"

namespace ka {
// assets.cpp's and loaded_prod.cpp's halves the binder uses (Windows files, faked)
std::map<std::string, std::string> g_mod_files;  // "<mod>/<rel>" -> bytes
KilnResult gate_read_mod_file(const std::string& mod, const std::string& rel, std::vector<uint8_t>* out, std::string* why) {
    const auto it = g_mod_files.find(mod + "/" + rel);
    if (it == g_mod_files.end()) return *why = "no such file", KILN_ERR_NOT_FOUND;
    out->assign(it->second.begin(), it->second.end());
    return KILN_OK;
}
KilnResult gate_texture_png(KilnOwner, const KilnAssetKey*, const void*, size_t, std::string* why) {
    *why = "textures are client-only";
    return KILN_ERR_UNAVAILABLE;
}
std::map<std::string, uint64_t> g_scalar;  // "<guid>@<offset>" -> bits
std::string scalar_key(const KilnAssetKey& k, size_t off) { return reg::guid_text(k.guid) + "@" + std::to_string(off); }
bool loaded_scalar_now(const KilnAssetKey& key, size_t offset, uint32_t, uint64_t* bits) {
    const auto it = g_scalar.find(scalar_key(key, offset));
    if (it == g_scalar.end()) return false;
    *bits = it->second;
    return true;
}
// The compare-exchange runs on a thread of its own in a game: here the test runs it when it says so (run_reverts), as the
// thread would some milliseconds after the Gate's turn, and answers the Gate with the revert's ticket (complete).
struct Revert {
    std::string at;
    uint64_t expect, bits, ticket;
};
std::vector<Revert> g_reverts;
void loaded_revert_async(const KilnAssetKey& key, size_t offset, uint32_t, uint64_t expect, uint64_t bits, std::string, uint64_t ticket) {
    g_reverts.push_back({scalar_key(key, offset), expect, bits, ticket});
}
size_t g_reverts_run = 0;
}  // namespace ka

namespace {
using nlohmann::json;
using gt::ks;

gt::Core g_core;
std::unique_ptr<kiln::gate::Gate> g_gate;

// kiln.internal.gate over the real core (the members the binder calls)
KilnResult KILN_CALL t_register(KilnOwner s, const KilnGateKindDesc* d, uint32_t* k, uint32_t* f) { return g_gate->register_kind(s, d, k, f); }
KilnResult KILN_CALL t_unregister(KilnOwner s, uint32_t k) { return g_gate->unregister_kind(s, k); }
KilnResult KILN_CALL t_note(KilnOwner o, uint32_t f, const KilnGateKey* k, const KilnContentValue* b, const KilnContentValue* a, uint32_t kind,
                            KilnStr src) {
    return g_gate->note(o, f, k, b, a, kind, src);
}
KilnResult KILN_CALL t_foreign(uint32_t f, const KilnGateKey* k, const KilnContentValue* v, KilnStr w) { return g_gate->foreign(f, k, v, w); }
KilnResult KILN_CALL t_owner_info(KilnOwner o, KilnGateOwnerInfo* out) { return g_gate->owner_info(o, out); }
KilnResult KILN_CALL t_complete(uint64_t t, const KilnGateResult* r) { return g_gate->complete(t, r); }
KilnGateInternalApi make_table() {
    KilnGateInternalApi t{};
    t.header = {sizeof t, KILN_GATE_INTERNAL_VERSION};
    t.kind_desc_size = sizeof(KilnGateKindDesc);
    t.bind_write_size = sizeof(KilnGateBindWrite);
    t.register_kind = &t_register, t.unregister_kind = &t_unregister, t.note = &t_note, t.foreign = &t_foreign;
    t.owner_info = &t_owner_info, t.complete = &t_complete;
    return t;
}
const KilnGateInternalApi g_table = make_table();

// kiln.content's kiln.internal.resource_rules, when the test says (g_rules_on): copy gives what an asset serves now, data rules'
// values in, with its lists brought into the copy (here: "<GUID's first byte>-AS-SERVED"), refuses one whose list cannot be read
// (first byte 0x44), and can't say for one (0x55: the type is not in its reflection). read gives the bytes without data rules
// ("<byte>-NO-RULES"): Overrides' read, not the Gate's.
bool g_rules_on = false;
int g_rules_reads = 0, g_rules_copies = 0;
KilnResult rules_answer(const KilnAssetKey* key, const char* what, void* buffer, size_t capacity, size_t* out_len, char* why, size_t why_cap) {
    if (key->guid[3] == 0x44) return std::snprintf(why, why_cap, "the list 'configs' could not be read there"), KILN_ERR_INVALID_ARGUMENT;
    if (key->guid[3] == 0x55) return KILN_ERR_UNAVAILABLE;
    char head[8];
    std::snprintf(head, sizeof head, "%02X", key->guid[3]);
    const std::string b = std::string(head) + what;
    *out_len = b.size();
    if (capacity < b.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buffer, b.data(), b.size());
    return KILN_OK;
}
KilnResult KILN_CALL r_read(const KilnAssetKey* key, void* buffer, size_t capacity, size_t* out_len, char* why, size_t why_cap) {
    ++g_rules_reads;
    return rules_answer(key, "-NO-RULES", buffer, capacity, out_len, why, why_cap);
}
KilnResult KILN_CALL r_copy(const KilnAssetKey* key, void* buffer, size_t capacity, size_t* out_len, char* why, size_t why_cap) {
    ++g_rules_copies;
    return rules_answer(key, "-AS-SERVED", buffer, capacity, out_len, why, why_cap);
}
const KilnResourceRulesApi g_rules = {{sizeof(KilnResourceRulesApi), KILN_RESOURCE_RULES_VERSION}, &r_read, nullptr, nullptr, &r_copy, nullptr, nullptr, nullptr, nullptr};

const void* KILN_CALL services(KilnStr name, uint32_t version) {
    if (std::string_view(name.ptr, name.len) == KILN_GATE_INTERNAL_SERVICE) return &g_table;
    if (std::string_view(name.ptr, name.len) == KILN_RESOURCE_RULES_SERVICE) return g_rules_on ? &g_rules : nullptr;
    return ka::fake_service(name, version);
}

uint64_t step = 0;
void turn() { g_gate->turn(KILN_WORLD_SERVER, ++step); }
// the revert threads: put the scalar back when it still holds what the writer left, and tell the Gate what became of it
void run_reverts() {
    for (; ka::g_reverts_run < ka::g_reverts.size(); ++ka::g_reverts_run) {
        const ka::Revert& r = ka::g_reverts[ka::g_reverts_run];
        KilnGateResult res{};
        res.size = sizeof res;
        res.ticket = r.ticket;
        if (ka::g_scalar[r.at] == r.expect) {
            ka::g_scalar[r.at] = r.bits;
            res.outcome = KILN_GATE_APPLIED;
        } else {
            res.outcome = KILN_GATE_REFUSED;
            std::snprintf(res.reason, sizeof res.reason, "gate:drifted: another writer changed it since");
        }
        if (r.ticket) g_gate->complete(r.ticket, &res);
    }
}
// the outcome of the Gate report's removed row of a ref ("" when there is none)
std::string removed_outcome(const std::string& ref) {
    const json rep = json::parse(gt::report(*g_gate), nullptr, false);
    std::string out;
    if (rep.is_object() && rep.contains("removed"))
        for (const json& r : rep["removed"])
            if (r.value("ref", std::string()) == ref) out = r.value("outcome", std::string());
    return out;
}
uint64_t gate_write(KilnOwner o, const std::string& ref, const std::string& value_json) {
    KilnGateWrite w{};
    w.size = sizeof w;
    w.kind = KILN_GATE_ONCE;
    w.ref = ks(ref);
    w.op = KILN_GATE_OP_SET;
    w.json = ks(value_json);
    uint64_t t = 0;
    return g_gate->write(o, &w, &t) == KILN_OK ? t : 0;
}
std::string gate_json(const std::string& ref) {
    std::string buf(1 << 16, '\0');
    size_t n = 0;
    const KilnResult rc = g_gate->read_json(ka::g_self, ks(ref), buf.data(), buf.size(), &n);
    return rc == KILN_OK ? buf.substr(0, n) : "<no read: " + std::to_string(rc) + ">";
}
json entry_of(const std::string& id) {
    const std::string e = ka::store_registry_entry(id);
    return e.empty() ? json() : json::parse(e);
}
}  // namespace

int main() {
    using namespace ka;
    KilnApi api{};
    api.log = log_line;
    api.service = services;
    g_api = &api;
    g_self = g_core.make("service:kiln-assets");
    g_core.world_thread[0] = g_core.world_thread[1] = g_core.world_thread[2] = std::this_thread::get_id();
    g_gate = std::make_unique<kiln::gate::Gate>(g_core.env());
    g_core.gate = g_gate.get();
    bool ok;
    const uint32_t item_type = type_hash("keen::ItemInfo", &ok);
    const Key item = key("22222222-3333-4444-5555-666666666666", item_type);
    const Key other = key("33333333-4444-5555-6666-777777777777", item_type);
    g_game[item] = {kItemHandle, "GAME-ITEM"};
    g_game[other] = {kItemHandle + 7, "GAME-OTHER"};
    g_S = 1;
    on_resource_system_ready(1);
    const std::string item_id = "game:resource.b5ce8765/22222222-3333-4444-5555-666666666666";
    const std::string other_id = "game:resource.b5ce8765/33333333-4444-5555-6666-777777777777";
    const std::string ref = "assets[" + item_id + "].override";

    std::puts("-- 1: kiln.assets registers the assets kind");
    gate_register_assets_kind();
    KilnGateField f{};
    f.size = sizeof f;
    KilnGateKey k{};
    gt::check(g_gate->resolve(ks(ref), &f, &k) == KILN_OK && f.space == KILN_GATE_SPACE_ASSET && (f.flags & KILN_GATE_F_LAYERED) &&
                  k.kind == KILN_GATE_KEY_ASSET && f.type == KILN_REGISTRY_TYPE_ID,
              "assets[<id>].override resolves: the asset space, LAYERED, an id-typed field, an asset key");
    KilnGateField f2{};
    f2.size = sizeof f2;
    KilnGateKey k2{};
    gt::check(g_gate->resolve(ks("assets[retex-a:resource.b5ce8765/22222222-3333-4444-5555-666666666666].override"), &f2, &k2) == KILN_OK &&
                  k2.a == k.a,
              "the same asset by another namespace is the same key");
    gt::check(g_gate->resolve(ks("assets[game:wand/1].override"), &f2, &k2) != KILN_OK || k2.a == 0, "an id that is no asset id names no key");

    std::puts("-- 2: a Gate write of override is the writing mod's layer, from a file of its own assets folder");
    const KilnOwner a = g_core.make("mod:retex-a"), b = g_core.make("mod:retex-b");
    g_mod_files["retex-a/item.bin"] = "A-FROM-FILE";
    const uint64_t t1 = gate_write(a, ref, R"("retex-a:file/item.bin")");
    turn();
    {
        const KilnGateResult r = gt::res(*g_gate, t1);
        gt::check(r.outcome == KILN_GATE_APPLIED, std::string("APPLIED: ") + r.reason);
    }
    gt::check(read(item) == "A-FROM-FILE" && by_handle(kItemHandle) == "A-FROM-FILE", "the store serves the file's bytes for the game's key");
    json e = entry_of(item_id);
    gt::check(e.is_object() && e["layers"].size() == 1 && e["layers"][0]["who"] == "retex-a" && e["layers"][0]["origin"] == "gate" &&
                  e["layers"][0]["source"] == "retex-a:file/item.bin" && e["source"] == "file",
              "the registry names the layer: retex-a, through the Gate, from its file: " + e.dump());
    const std::string ro = gate_json(ref), rl = gate_json("assets[" + item_id + "].layers"), rk = gate_json("assets[" + item_id + "].kind"),
                      rs = gate_json("assets[" + item_id + "].source");
    gt::check(ro == R"("retex-a:file/item.bin")" && rl == "1" && rk == R"("resource")" && rs == R"("file")",
              "read through the Gate: override, layers, kind, source: " + ro + " " + rl + " " + rk + " " + rs);

    std::puts("-- 3: another mod's override from another asset of the same kind: served over the first, both named");
    const uint64_t t2 = gate_write(b, ref, json(other_id).dump());
    turn();
    gt::check(gt::res(*g_gate, t2).outcome == KILN_GATE_APPLIED && read(item) == "GAME-OTHER", "B serves the other asset's bytes");
    // review-gate-g12: read through the Gate right after the change (no kept build: that entry's registrations alone)
    const std::string used_now = gate_json("assets[" + other_id + "].usedBy");
    gt::check(used_now == json::array({item_id}).dump(), "the other asset's usedBy names the asset served with its bytes: " + used_now);
    e = entry_of(item_id);
    gt::check(e["layers"].size() == 2 && e["winner"] == "retex-b" && e["layers"][1]["source"] == other_id, "two layers, retex-b served: " + e.dump());
    const json rep = json::parse(store_registry_json());
    bool conflict = false;
    for (const json& c : rep["conflicts"]) conflict = conflict || (c["asset"] == item_id && c["winner"] == "retex-b");
    gt::check(conflict, "the report's conflict line names both owners");
    const json other_e = entry_of(other_id);
    gt::check(other_e.is_null() || (other_e.contains("usedBy") && other_e["usedBy"][0] == item_id),
              "an asset another layer serves lists it in usedBy when it has an entry");
    const std::string used_kept = gate_json("assets[" + other_id + "].usedBy");
    gt::check(used_kept == json::array({item_id}).dump(), "and from the kept build alike: " + used_kept);
    std::string jbuf(1 << 16, '\0');
    size_t jn = 0;
    gt::check(g_gate->journal_json(ks(ref), jbuf.data(), jbuf.size(), &jn) == KILN_OK && jbuf.find("retex-b") != std::string::npos,
              "the Gate's journal of the field is the binder's entry");

    std::puts("-- 3b: with kiln.content's data rules: the other asset as it serves now, rules' values in (33.22), every list in it; one that "
              "can't be copied is refused");
    {
        const Key rules_bad = key("44444444-4444-5555-6666-777777777777", item_type);
        const Key rules_unknown = key("55555555-4444-5555-6666-777777777777", item_type);
        g_game[rules_bad] = {kItemHandle + 8, "GAME-BAD"};
        g_game[rules_unknown] = {kItemHandle + 9, "GAME-UNKNOWN"};
        g_rules_on = true;
        const uint64_t r1 = gate_write(b, ref, json(other_id).dump());
        turn();
        gt::check(gt::res(*g_gate, r1).outcome == KILN_GATE_APPLIED && read(item) == "33-AS-SERVED" && g_rules_copies > 0 && g_rules_reads == 0,
                  "what the other asset serves now (its rules' values, a clone's own fields), made whole, is served: " + read(item));
        const uint64_t r2 = gate_write(b, ref, json("game:resource.b5ce8765/44444444-4444-5555-6666-777777777777").dump());
        turn();
        const KilnGateResult refused = gt::res(*g_gate, r2);
        gt::check(refused.outcome == KILN_GATE_REFUSED && std::string(refused.reason).find("'configs'") != std::string::npos &&
                      read(item) == "33-AS-SERVED",
                  std::string("a list that can't be read: refused, naming it, nothing changed: ") + refused.reason);
        const uint64_t r3 = gate_write(b, ref, json("game:resource.b5ce8765/55555555-4444-5555-6666-777777777777").dump());
        turn();
        gt::check(gt::res(*g_gate, r3).outcome == KILN_GATE_APPLIED && read(item) == "GAME-UNKNOWN",
                  "kiln.content can't say (a type outside its reflection): the bytes as served: " + read(item));
        g_rules_on = false;
        const uint64_t r4 = gate_write(b, ref, json(other_id).dump());
        turn();
        gt::check(gt::res(*g_gate, r4).outcome == KILN_GATE_APPLIED && read(item) == "GAME-OTHER",
                  "without kiln.content (no data rules): the bytes as served, as before");
    }

    std::puts("-- 4: refusals, per write");
    const uint64_t t3 = gate_write(b, ref, R"("retex-a:file/item.bin")");
    const uint64_t t4 = gate_write(b, ref, R"("game:resource.12345678/33333333-4444-5555-6666-777777777777")");
    const uint64_t t5 = gate_write(b, "assets[" + item_id + "].kind", R"("model")");
    turn();
    const KilnGateResult r3 = gt::res(*g_gate, t3), r4 = gt::res(*g_gate, t4);  // a result is kept until it is read twice
    gt::check(r3.outcome == KILN_GATE_REFUSED && std::string(r3.reason).find("own assets folder") != std::string::npos,
              "a file of another mod's folder: refused");
    gt::check(r4.outcome == KILN_GATE_REFUSED && std::string(r4.reason).find("same kind") != std::string::npos,
              std::string("an asset of another kind: refused: ") + r4.reason);
    gt::check(gt::res(*g_gate, t5).outcome == KILN_GATE_REFUSED, "a read-only field: refused");
    gt::check(read(item) == "GAME-OTHER" && entry_of(item_id)["layers"].size() == 2, "a refusal changes nothing");

    std::puts("-- 5: the writer's layer off: an empty override, and the mod's removal");
    const uint64_t t6 = gate_write(b, ref, R"("")");
    turn();
    gt::check(gt::res(*g_gate, t6).outcome == KILN_GATE_APPLIED && read(item) == "A-FROM-FILE" && entry_of(item_id)["layers"].size() == 1,
              "an empty override takes the writer's layer off: A served again");
    g_core.revoke(a);
    op_revert_owner(a);  // kiln.assets' own revoke observer does this in a game
    turn();
    turn();
    gt::check(read(item) == "GAME-ITEM" && entry_of(item_id).is_null(), "the mod removed: its layer is gone, the game's bytes are served");

    std::puts("-- 5b: an asset the game does not have: the writing mod's own new one is replaced by its next write");
    {
        const KilnOwner c = g_core.make("mod:retex-c"), d = g_core.make("mod:retex-d");
        const Key added = key("44444444-5555-6666-7777-888888888888", item_type);
        const std::string added_ref = "assets[retex-c:resource.b5ce8765/44444444-5555-6666-7777-888888888888].override";
        g_mod_files["retex-c/one.bin"] = "C-ONE", g_mod_files["retex-c/two.bin"] = "C-TWO", g_mod_files["retex-d/item.bin"] = "D-ITEM";
        const auto by_key = [&] {  // the handle the game's ResourceByKey hook answers, 0 for none
            ReadGuard g;
            const Served* sv = g_res.load()->key(added);
            return sv && sv->is_new ? sv->handle : 0u;
        };
        const uint64_t w1 = gate_write(c, added_ref, R"("retex-c:file/one.bin")");
        turn();
        const uint32_t h = by_key();
        gt::check(gt::res(*g_gate, w1).outcome == KILN_GATE_APPLIED && read(added) == "C-ONE" && h && by_handle(h) == "C-ONE", "the first write makes a new resource");
        const uint64_t w2 = gate_write(c, added_ref, R"("retex-c:file/two.bin")");
        turn();
        gt::check(gt::res(*g_gate, w2).outcome == KILN_GATE_APPLIED && read(added) == "C-TWO" && by_key() == h && by_handle(h) == "C-TWO",
                  "the next write replaces its bytes, and the game keeps the handle: " + read(added));
        gate_write(d, added_ref, R"("retex-d:file/item.bin")");
        turn();
        gt::check(read(added) == "D-ITEM" && by_key() == h && by_handle(h) == "D-ITEM", "another mod's override of it is served under its handle: " + read(added));
        op_revert_owner(d);
        g_core.revoke(d);
        turn();
        gt::check(read(added) == "C-TWO" && by_key() == h, "that mod gone, the first one's bytes are served again: " + read(added));
        op_revert_owner(c);
        g_core.revoke(c);
        turn();
    }

    std::puts("-- 6: a run-time writer's loaded scalar: journaled as its one-time write, put back when it is removed");
    const KilnOwner pkg = g_core.make("mod:sfi-pack");
    KilnAssetKey ik{};
    std::memcpy(ik.guid, item.g, 16);
    ik.type = item.type;
    g_scalar[scalar_key(ik, 24)] = 9;
    gate_note_loaded(pkg, ik, 24, 4, 7, 9, "shroudforge:pack");
    turn();
    const std::string place = "assets[" + item_id + "@24:4].loaded";
    jn = 0;
    gt::check(g_gate->journal_json(ks(place), jbuf.data(), jbuf.size(), &jn) == KILN_OK, "the place has a journal");
    gt::check(gate_json(place) == "9", "read through the Gate: the scalar now (9)");
    const std::string grep = gt::report(*g_gate);
    gt::check(grep.find("sfi-pack") != std::string::npos, "the Gate's report names the writer");
    g_core.revoke(pkg);
    for (int i = 0; i < 4; ++i) turn();
    const std::string place_ref = "assets[" + item_id + "@24:4].loaded";
    gt::check(g_reverts.size() == 1 && g_reverts[0].bits == 7 && g_reverts[0].expect == 9 && g_scalar[scalar_key(ik, 24)] == 9,
              "removed: the binder's compare-exchange back to 7 is started off the world thread (not done yet)");
    // review-gate-g12: the report is honest: not "reverted" before the thread put it back
    gt::check(removed_outcome(place_ref) == "pending", "the Gate's removed row says pending until then: " + removed_outcome(place_ref));
    run_reverts();
    turn();
    gt::check(g_scalar[scalar_key(ik, 24)] == 7 && removed_outcome(place_ref) == "reverted",
              "the thread put it back (7) and answered: the row says reverted: " + removed_outcome(place_ref));
    // the thread finds another writer's value (the game changed it between the Gate's check and the compare-exchange)
    g_scalar[scalar_key(ik, 32)] = 11;
    const KilnOwner pkg3 = g_core.make("mod:sfi-pack-3");
    gate_note_loaded(pkg3, ik, 32, 4, 10, 11, "shroudforge:pack3");
    turn();
    g_core.revoke(pkg3);
    for (int i = 0; i < 4; ++i) turn();
    const std::string place3 = "assets[" + item_id + "@32:4].loaded";
    gt::check(g_reverts.size() == 2 && removed_outcome(place3) == "pending", "a second revert started: pending: " + removed_outcome(place3));
    g_scalar[scalar_key(ik, 32)] = 12;  // another writer, before the thread's compare-exchange
    run_reverts();
    turn();
    gt::check(g_scalar[scalar_key(ik, 32)] == 12 && removed_outcome(place3) == "drifted",
              "its compare-exchange found another value: kept, the row says drifted: " + removed_outcome(place3));
    g_scalar[scalar_key(ik, 40)] = 5;
    const KilnOwner pkg2 = g_core.make("mod:sfi-pack-2");
    gate_note_loaded(pkg2, ik, 40, 4, 3, 5, "shroudforge:pack2");
    turn();
    g_scalar[scalar_key(ik, 40)] = 6;  // the game (or another writer) changed it since
    g_core.revoke(pkg2);
    for (int i = 0; i < 4; ++i) turn();
    gt::check(g_reverts.size() == 2 && g_scalar[scalar_key(ik, 40)] == 6 &&
                  removed_outcome("assets[" + item_id + "@40:4].loaded") == "drifted",
              "changed since the Gate's own check: drifted, kept (no revert attempted)");

    std::puts("-- 7: a Gate read of a reference never builds every entry (a world thread may read it; 10,000 layers)");
    {
        const KilnOwner many = g_core.make("mod:many-assets");
        for (int i = 0; i < 10000; ++i) {
            char g[40];
            std::snprintf(g, sizeof g, "99999999-0000-0000-0000-%012d", i);
            put(many, key(g, 0x51515151u), "P", KILN_ASSET_PUT_NEW);
        }
        const std::string decl = R"({"id": "fx-mod:vfx/burst", "asset": "game:resource.b5ce8765/22222222-3333-4444-5555-666666666666", "mod": "fx-mod"})";
        gt::check(op_ref_declare(g_self, KilnStr{decl.data(), decl.size()}) == KILN_OK, "a reference declared (the registry changed)");
        const auto r0 = std::chrono::steady_clock::now();
        const std::string ref_kind = gate_json("assets[fx-mod:vfx/burst].kind");
        const auto r1 = std::chrono::steady_clock::now();
        put(many, key("99999999-0000-0000-0000-999999999999", 0x51515151u), "P", KILN_ASSET_PUT_NEW);  // changed again
        const auto f0 = std::chrono::steady_clock::now();
        const std::string all = store_registry_json();
        const auto f1 = std::chrono::steady_clock::now();
        const double ref_ms = std::chrono::duration<double, std::milli>(r1 - r0).count(),
                     full_ms = std::chrono::duration<double, std::milli>(f1 - f0).count();
        std::printf("COST 10,000 layers: a reference's Gate read after a change %.3f ms, every entry built %.1f ms\n", ref_ms, full_ms);
        gt::check(ref_kind == R"("vfx")" && ref_ms * 10 < full_ms,
                  "the reference's read builds that entry alone (" + std::to_string(ref_ms) + " ms against " + std::to_string(full_ms) + " ms): " + ref_kind);
        const std::string ref_used = gate_json("assets[" + item_id + "].usedBy");
        gt::check(ref_used.find("fx-mod:vfx/burst") != std::string::npos, "the asset it names lists it in usedBy: " + ref_used);
        g_core.revoke(many);
        op_revert_owner(many);
        const std::string rid = "fx-mod:vfx/burst";
        op_ref_remove(g_self, KilnStr{rid.data(), rid.size()});
    }

    std::printf("gate-binder: %d passed, %d failed\n", gt::g_pass, gt::g_fail);
    g_gate.reset();
    return gt::g_fail ? 1 : 0;
}
