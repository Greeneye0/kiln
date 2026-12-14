// SPDX-License-Identifier: MIT
// Host test of registry.json (registry/report.cpp): the document compose()'s Result gives (fields with every writer, conflict
// lines with their certainty, refused edits, raw members, added entries), its caps and kiln.log's lines. argv[1] (optional):
// where to write the document it builds, for a schema check against schema/state-registry.schema.json.
#include <cstdio>
#include <chrono>
#include <cstring>
#include <fstream>
#include <future>
#include <map>
#include <stdexcept>
#include <string>

#include "../registry/report.h"
#include "../registry/report_writer.h"
#include "../registry/status_fill.h"
#include "services/kiln_registry.h"

using namespace kc::registry;

static int g_fail = 0, g_pass = 0;
#define CHECK(cond, what)                                                       \
    do {                                                                        \
        if (cond) ++g_pass;                                                     \
        else {                                                                  \
            ++g_fail;                                                           \
            std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, what);          \
        }                                                                       \
    } while (0)

static Schema schema() {
    Schema s;
    RegistrySpec items;
    items.name = "items", items.version = "1.0.0", items.raw = true;
    FieldSpec ms;
    ms.name = "maxStack", ms.type = FieldType::Int, ms.min = 1, ms.max = 65535, ms.applies = Applies::WorldLoad;
    FieldSpec perks;
    perks.name = "perks", perks.type = FieldType::List, perks.element = FieldType::Id, perks.max_items = 5, perks.applies = Applies::Now;
    items.fields[ms.name] = ms;
    items.fields[perks.name] = perks;
    s.registries["items"] = items;
    RegistrySpec bal;
    bal.name = "balance", bal.version = "1.1.0", bal.add = bal.remove = false;
    FieldSpec cap;
    cap.name = "levelCap", cap.type = FieldType::Int, cap.min = 1, cap.max = 100, cap.applies = Applies::Restart;
    bal.fields[cap.name] = cap;
    s.registries["balance"] = bal;
    return s;
}

static const std::string kLogs = "game:material_t1_wood_logs", kStone = "game:material_t1_stone", kSword = "game:weapon_t1_sword";

static BaseModel base() {
    BaseModel b;
    auto item = [](const std::string& id, int64_t stack) {
        BaseModel::Entry e;
        e.id = id;
        e.fields["maxStack"] = Value::integer(stack);
        e.fields["perks"] = Value::of_list({});
        return e;
    };
    b.registries["items"] = {item(kLogs, 10), item(kStone, 20), item(kSword, 1)};
    BaseModel::Entry bal;
    bal.id = "game:balance";
    bal.fields["levelCap"] = Value::integer(50);
    b.registries["balance"] = {bal};
    b.raw = [](const std::string&, const std::string&, const std::string& key, std::string* why) -> std::optional<RawMember> {
        if (key != "damagesetup.dmgmod") return *why = "no member " + key, std::nullopt;
        RawMember m;
        m.spec.name = "damageSetup.dmgMod", m.spec.type = FieldType::Float, m.spec.applies = Applies::Now;
        m.value = Value::number(1.0);
        return m;
    };
    return b;
}

static Batch batch(const Schema& s, const std::string& mod, const std::string& stage, const std::string& edits) {
    Batch b;
    std::vector<Refusal> r;
    std::string err;
    if (!parse_batch(std::string(R"({"ir": 1, "mod": ")") + mod + R"(", "stage": ")" + stage + R"(", "source": "content/)" + mod + R"(.json", "edits": )" + edits + "}", s, &b, &r, &err))
        std::printf("batch: %s\n", err.c_str());
    return b;
}

static ModInput mod(const std::string& id, std::vector<Batch> batches) {
    ModInput m;
    m.id = id;
    m.batches = std::move(batches);
    return m;
}

static const json* row(const json& doc, const std::string& reg, const std::string& id, const std::string& field) {
    if (!doc.contains("fields")) return nullptr;
    for (const json& f : doc["fields"])
        if (f.value("registry", "") == reg && f.value("id", "") == id && f.value("field", "") == field) return &f;
    return nullptr;
}

static int count_kind(const json& doc, const char* kind) {
    int n = 0;
    if (doc.contains("conflicts"))
        for (const json& c : doc["conflicts"]) n += c.value("kind", "") == kind;
    return n;
}

int main(int argc, char** argv) {
    const Schema s = schema();
    const BaseModel b = base();
    OldWrite pack;
    pack.kind = WriterKind::OldPack, pack.mod = "oldstacks", pack.who = "oldstacks: content/a.json", pack.field = {"items", kLogs, "maxStack"};
    pack.op.set = true, pack.op.value = Value::integer(100);
    OldWrite sf;
    sf.kind = WriterKind::ArchiveWriter, sf.who = "shroudforge:betterstacks", sf.field = {"items", kStone, "maxStack"};
    sf.op.set = true, sf.op.value = Value::integer(25);
    const Result r = compose(s, b, {pack, sf},
                             {mod("bigstacks", {batch(s, "bigstacks", "alter", R"([{"registry": "items", "select": {"id": "game:material_*"}, "field": "maxStack", "op": {"mul": 4}},
                                                                                   {"registry": "balance", "select": {"id": "game:balance"}, "field": "levelCap", "op": 60, "exclusive": true}])")}),
                              mod("caps", {batch(s, "caps", "alter", R"([{"registry": "balance", "select": {"id": "game:balance"}, "field": "levelCap", "op": 70},
                                                                         {"registry": "items", "select": {"id": "game:nothing"}, "field": "maxStack", "op": 3}])")}),
                              mod("blades", {batch(s, "blades", "add", R"([{"registry": "items", "entry": "add", "id": "blades:edge", "like": "game:weapon_t1_sword", "fields": {"maxStack": 2}}])"),
                                             batch(s, "blades", "alter", R"([{"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"DamageSetup.DmgMod": {"mul": 2}}},
                                                                             {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "field": "perks", "list": {"append": ["game:perk_sharp"]}}])")})});
    ReportMeta meta;
    meta.pid = 1234, meta.written = "2026-11-20T16:00:00Z", meta.kiln = "0.2.0-dev.31", meta.generation = 1;
    meta.regmap = {"server", std::string(64, 'f'), "regmap/server/" + std::string(64, 'f') + ".json", true};
    meta.order = {{"bigstacks", "1.2.0", "9c1f"}, {"caps", "1.0.0", "77aa"}, {"blades", "0.3.0", "0b0b"}};
    const json doc = report_json(s, r, meta);

    // ---- the head ----
    CHECK(doc.value("format", 0) == 1 && doc.value("pid", 0) == 1234 && doc.value("written", "") == "2026-11-20T16:00:00Z" && doc.value("phase", "") == "start" &&
              doc.value("generation", 0) == 1 && doc.value("kiln", "") == "0.2.0-dev.31",
          "head: format, pid, written, phase start, generation, kiln");
    CHECK(doc.contains("schema") && doc["schema"].value("registrySchema", 0) == 1 && doc["schema"]["registries"].value("balance", "") == "1.1.0",
          "schema: the format and each registry's version");
    CHECK(doc.contains("regmap") && doc["regmap"].value("side", "") == "server" && doc["regmap"].value("verified", false), "regmap: side, record, verified");
    CHECK(doc.contains("base") && doc["base"].value("origin", "") == "live" && doc["base"].value("writer", "") == "none", "base: origin and archive writer (S5/S10 fill them)");
    CHECK(doc.contains("order") && doc["order"].size() == 3 && doc["order"][0].value("mod", "") == "bigstacks" && doc["order"][0].value("editsHash", "") == "9c1f" &&
              doc.value("orderSource", "") == "kiln.host",
          "order: the mods as the stage ran them, and where the order came from");

    // ---- field rows: base, writers below and above, result, winner ----
    const json* logs = row(doc, "items", kLogs, "maxStack");
    CHECK(logs && (*logs).value("applies", "") == "worldLoad" && (*logs)["base"].value("value", 0) == 10 && (*logs)["base"].value("origin", "") == "archive",
          "a field row: applies from the schema, the base value and its origin");
    CHECK(logs && (*logs)["writers"].size() == 2 && (*logs)["writers"][0].value("kind", "") == "oldPack" && (*logs)["writers"][0].value("mod", "") == "oldstacks" &&
              (*logs)["writers"][0].value("value", 0) == 100 && (*logs)["writers"][1].value("kind", "") == "registry" &&
              (*logs)["writers"][1].value("stage", "") == "alter" && (*logs)["writers"][1]["op"].value("mul", 0.0) == 4 &&
              (*logs)["writers"][1].value("source", "") == "content/bigstacks.json" && (*logs)["writers"][1].value("n", 99) == 0,
          "writers in the order they apply: the old pack below, the registry edit with its stage, op, source and ordinal");
    CHECK(logs && (*logs).value("result", 0) == 400 && (*logs).value("winner", "") == "bigstacks", "result and winner");
    const json* stone = row(doc, "items", kStone, "maxStack");
    CHECK(stone && (*stone)["writers"][0].value("kind", "") == "archiveWriter" && (*stone)["writers"][0].value("certainty", "") == "named" &&
              (*stone)["writers"][0].value("who", "") == "shroudforge:betterstacks" && (*stone)["writers"][1].value("certainty", "") == "certain",
          "an archive-writer package is named, Kiln's own writers are certain");
    const json* raw = row(doc, "items", kSword, "DamageSetup.DmgMod");
    CHECK(raw && (*raw).value("raw", false) && (*raw).value("applies", "") == "now" && (*raw).value("result", 0.0) == 2.0 &&
              (*raw)["writers"][0].value("raw", "") == "DamageSetup.DmgMod",
          "a raw member's row: the path as written, raw: true, applies from the member");
    const json* perks = row(doc, "items", kSword, "perks");
    CHECK(perks && (*perks)["writers"][0].contains("list") && (*perks)["writers"][0]["list"].contains("append") && (*perks)["result"].size() == 1,
          "a list row: the list op and the resulting list");
    const json* added = row(doc, "items", "blades:edge", "maxStack");
    CHECK(added && (*added)["base"].value("origin", "") == "added" && (*added).value("result", 0) == 2, "an added entry's base is reported as added");
    CHECK(doc.contains("added") && doc["added"].size() == 1 && doc["added"][0].value("id", "") == "blades:edge", "added entries listed");

    CHECK(doc["added"][0].value("state", "") == "pendingWorld" && doc["added"][0].value("mod", "") == "blades" && doc["added"][0].value("like", "") == "game:weapon_t1_sword", "entry reports distinguish pending native registration and retain Kiln provenance");
    auto entry_meta = meta; entry_meta.world_load = true;
    CHECK(report_json(s, r, entry_meta)["added"][0].value("state", "") == "registered", "world entry reports identify registered additions");
    Result hidden; hidden.removed.push_back({"recipes", "game:planks"}); hidden.removals[{"recipes", "game:planks"}] = {"hide", "content/hide.json", Stage::Alter, 2, "hidden by hide"};
    const auto hidden_doc = report_json(s, hidden, entry_meta);
    CHECK(hidden_doc["removed"][0].value("state", "") == "hidden" && hidden_doc["removed"][0].value("mod", "") == "hide" && hidden_doc["removed"][0].value("reason", "") == "hidden by hide", "removal reports expose accepted visibility outcome and its author, never a deletion claim");

    // ---- conflicts and refusals ----
    CHECK(count_kind(doc, "composedOn") == 2 && count_kind(doc, "exclusive") == 1, "conflicts: composed on the old pack and the archive writer's value; one exclusive");
    bool exclusive_ok = false, named_ok = false;
    for (const json& c : doc["conflicts"]) {
        if (c.value("kind", "") == "exclusive")
            exclusive_ok = c.value("winner", "") == "bigstacks" && c.value("loser", "") == "caps" && c.value("field", "") == "balance[game:balance].levelCap" &&
                           c.value("certainty", "") == "certain" && !c.value("text", "").empty();
        if (c.value("kind", "") == "composedOn" && c.value("loser", "") == "shroudforge:betterstacks") named_ok = c.value("certainty", "") == "named";
    }
    CHECK(exclusive_ok, "the exclusive conflict names winner, loser, field and text");
    CHECK(named_ok, "a conflict with an archive-writer package is named");
    CHECK(doc.contains("refused") && doc["refused"].size() == 2, "both refusals listed (the exclusive loser and the missing entry)");
    bool missing_ok = false;
    for (const json& x : doc["refused"])
        missing_ok = missing_ok || (x.value("mod", "") == "caps" && x.value("n", 0) == 1 && x.value("stage", "") == "alter" &&
                                    x.value("source", "") == "content/caps.json" && x.value("reason", "").find("no entry") != std::string::npos);
    CHECK(missing_ok, "a refusal names mod, source, stage, ordinal and reason");
    CHECK(doc.contains("counts") && doc["counts"].value("fields", 0) == 6 && doc["counts"].value("conflicts", 0) == 3 && doc["counts"].value("refused", 0) == 2 &&
              doc["counts"].value("added", 0) == 1,
          "counts: the totals");
    CHECK(doc.contains("truncated") && doc["truncated"].value("fields", 1) == 0 && doc["truncated"].value("conflicts", 1) == 0, "nothing cut");

    // ---- world load: same rows, the phase says it ----
    ReportMeta wl = meta;
    wl.world_load = true, wl.generation = 2;
    const json doc2 = report_json(s, r, wl);
    CHECK(doc2.value("phase", "") == "worldLoad" && doc2.value("generation", 0) == 2 && doc2["fields"].size() == doc["fields"].size(), "phase worldLoad");

    // ---- an origin from S5 / S10 ----
    ReportMeta o = meta;
    o.origin = [](const FieldRef& f) { return f.id == kStone ? std::string("archiveWriter") : std::string("archive"); };
    const json doc3 = report_json(s, r, o);
    const json* st3 = row(doc3, "items", kStone, "maxStack");
    CHECK(st3 && (*st3)["base"].value("origin", "") == "archiveWriter", "the base origin comes from the model when it says");

    // ---- caps: rows past a cap are left out and counted ----
    {
        ReportCaps small;
        small.fields = 2, small.conflicts = 1, small.refused = 1, small.entries = 0;
        Result texts = r;
        texts.game_texts[{"items", "game:plank"}].texts["name"]["*"] = "Board";
        const json cut = report_json(s, texts, meta, small);
        CHECK(cut["gameTexts"].empty() && cut["counts"].value("gameTexts", 0) == 1 &&
              cut["truncated"].value("gameTexts", 0) == 1, "omitted game texts are counted");
        CHECK(cut["fields"].size() == 2 && cut["truncated"].value("fields", 0) == 4 && cut["conflicts"].size() == 1 && cut["truncated"].value("conflicts", 0) == 2 &&
                  cut["refused"].size() == 1 && cut["truncated"].value("refused", 0) == 1 && cut["added"].empty() && cut["truncated"].value("added", 0) == 1 &&
                  cut["counts"].value("fields", 0) == 6,
              "caps: rows cut, counted under truncated, totals kept");
    }

    // ---- kiln.log: one line per refused edit, then one per conflict, at most caps.log, then a total ----
    {
        const std::vector<std::string> log = report_log(r);
        CHECK(log.size() == 6 && log.back().find("3 conflicts") != std::string::npos && log.back().find("2 refused") != std::string::npos,
              "kiln.log: three conflict lines, two refusals, one total");
        CHECK(!log.empty() && log[0].rfind("registry: ", 0) == 0, "kiln.log lines start with registry:");
        ReportCaps two;
        two.log = 2;
        const std::vector<std::string> cut = report_log(r, two);
        CHECK(cut.size() == 3 && cut.back().find("3 not in kiln.log") != std::string::npos, "kiln.log: at most caps.log lines plus the total, which says how many were left out");
        CHECK(report_log(Result{}).empty(), "kiln.log: nothing to say, no line");
    }

    // ---- many conflicts: the log stays at 50 lines plus the total ----
    {
        BaseModel big = b;
        for (int i = 0; i < 120; ++i) {
            BaseModel::Entry e;
            e.id = "game:thing_" + std::to_string(i);
            e.fields["maxStack"] = Value::integer(5);
            big.registries["items"].push_back(e);
        }
        const Result many = compose(s, big, {}, {mod("a", {batch(s, "a", "alter", R"([{"registry": "items", "select": {"id": "game:thing_*"}, "field": "maxStack", "op": 7}])")}),
                                                 mod("b", {batch(s, "b", "alter", R"([{"registry": "items", "select": {"id": "game:thing_*"}, "field": "maxStack", "op": 8}])")})});
        CHECK(many.lines.size() == 120 && report_log(many).size() == 51, "120 conflicts: 50 lines and the total");
        Result with_refusal = many;
        Refusal x;
        x.mod = "c", x.source = "content/c.json", x.n = 3, x.reason = "Unmapped: items.block is not mapped";
        with_refusal.refused.push_back(x);
        const std::vector<std::string> log = report_log(with_refusal);
        CHECK(log.size() == 51 && log[0].find("refused c content/c.json #3") != std::string::npos && log.back().find("1 refused edit") != std::string::npos,
              "a refusal is in kiln.log even behind 120 conflicts: refusals come first within the cap");
    }

    // ---- refusals of raw paths say raw (readers hide them); a misspelled Kiln field is not raw, so its reason stays readable ----
    {
        const Result rr = compose(s, b, {}, {mod("adv", {batch(s, "adv", "alter", R"([{"registry": "items", "select": {"id": "game:nothing"}, "raw": {"DamageSetup.DmgMod": {"mul": 2}}},
                                                                                     {"registry": "items", "select": {"id": "game:nothing"}, "field": "maxStack", "op": 3}])")})});
        const json d = report_json(s, rr, meta);
        bool raw_ok = false, kiln_ok = false;
        for (const json& x : d["refused"]) {
            if (x.value("field", "") == "DamageSetup.DmgMod") raw_ok = x.value("raw", false);
            if (x.value("field", "") == "maxStack") kiln_ok = !x.contains("raw");
        }
        CHECK(raw_ok, "a refused raw edit's row says raw: true");
        CHECK(kiln_ok, "a refused Kiln field edit's row has no raw member");
        Batch bt;
        std::vector<Refusal> ir;
        std::string err;
        parse_batch(std::string(R"({"ir": 1, "mod": "adv", "stage": "alter", "source": "content/adv.json", "edits": [
                         {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"DamageSetup.DmgMod": {"pow": 2}}},
                         {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "field": "maxStak", "op": 3}]})"),
                    s, &bt, &ir, &err);
        bool ir_raw = false, ir_typo = false;
        for (const Refusal& x : ir) {
            if (x.field == "DamageSetup.DmgMod") ir_raw = x.raw;
            if (x.field == "maxStak") ir_typo = !x.raw && x.reason.find("maxStak") != std::string::npos;
        }
        CHECK(ir_raw, "the IR reader marks a refused raw edit raw");
        CHECK(ir_typo, "a misspelled field is refused as itself, not raw, with a reason naming it");
    }

    // ---- dev.32 R2d: a raw map's rows (buffs.configs): a key's own chain is marked, a key that is a named field's place is that
    // field's row with the writer's key, its conflict line and a refused key edit say rawMap ----
    json rawmap_doc;
    {
        Schema ms;
        RegistrySpec buffs;
        buffs.name = "buffs", buffs.version = "0.1.2", buffs.add = buffs.remove = false;
        FieldSpec mag;
        mag.name = "magnitude", mag.type = FieldType::Float, mag.min = -1e6, mag.max = 1e6, mag.applies = Applies::Now, mag.ops = FieldOps::Number;
        FieldSpec cfg;
        cfg.name = "configs", cfg.type = FieldType::Map, cfg.keys = "configId", cfg.raw_tier = true, cfg.applies = Applies::Now, cfg.ops = FieldOps::Number;
        buffs.fields[mag.name] = mag;
        buffs.fields[cfg.name] = cfg;
        ms.registries["buffs"] = buffs;
        auto cell = [](const char* kind, Value v) {
            Value c;
            c.kind = Value::Struct, c.keys = {"kind", "value"}, c.list = {Value::text(kind), std::move(v)};
            return c;
        };
        BaseModel mb;
        BaseModel::Entry burn;
        burn.id = "game:buff_burn";
        burn.fields["magnitude"] = Value::number(3);
        Value m;
        m.kind = Value::Struct, m.keys = {"0x33333333", "0xfe2ff8bc"}, m.list = {cell("float", Value::number(0.5)), cell("sint32", Value::integer(3))};
        burn.fields["configs"] = m;
        burn.covers = {{"configs.0xfe2ff8bc", "magnitude"}};
        mb.registries["buffs"] = {burn};
        const Result rr = compose(ms, mb, {},
            {mod("named", {batch(ms, "named", "alter", R"([{"registry": "buffs", "select": {"id": "game:buff_burn"}, "field": "magnitude", "op": 5}])")}),
             mod("raw", {batch(ms, "raw", "alter", R"([{"registry": "buffs", "select": {"id": "game:buff_burn"}, "field": "configs.0xfe2ff8bc", "op": 6},
                                                      {"registry": "buffs", "select": {"id": "game:buff_burn"}, "field": "configs.0x33333333", "op": {"mul": 2}},
                                                      {"registry": "buffs", "select": {"id": "game:buff_burn"}, "field": "configs.0x44444444", "op": 1}])")})});
        rawmap_doc = report_json(ms, rr, meta);
        const json* own = row(rawmap_doc, "buffs", "game:buff_burn", "configs.0x33333333");
        CHECK(own && own->value("rawMap", false) && own->value("result", 0.0) == 1.0 && own->value("applies", "") == "now",
              "a raw map key's own chain: its row says rawMap, its result, the map's applies");
        const json* named = row(rawmap_doc, "buffs", "game:buff_burn", "magnitude");
        CHECK(named && !named->contains("rawMap") && (*named)["writers"].size() == 2 && !(*named)["writers"][0].contains("rawMap") &&
                  (*named)["writers"][1].value("rawMap", "") == "configs.0xfe2ff8bc" && named->value("winner", "") == "raw" &&
                  !row(rawmap_doc, "buffs", "game:buff_burn", "configs.0xfe2ff8bc"),
              "a key that is the named field's place: one row, the named field's, its raw writer names the key; no row of the key");
        bool line = false, refused = false;
        for (const json& c : rawmap_doc["conflicts"])
            line = line || (c.value("field", "") == "buffs[game:buff_burn].magnitude" && c.value("rawMap", "") == "configs.0xfe2ff8bc" && c.value("winner", "") == "raw");
        for (const json& x : rawmap_doc["refused"])
            refused = refused || (x.value("field", "") == "configs.0x44444444" && x.value("rawMap", false) && x.value("mod", "") == "raw");
        CHECK(line, "the conflict between the two names of one place says rawMap and names its key");
        CHECK(refused, "a refused key edit (a config the buff does not carry) says rawMap");
    }

    // A successful game-base edit can have an overflowing hypothetical stacked result. Report that reason, not the base.
    {
        Result result;
        auto& field = result.fields[{"items", kLogs, "maxStack"}];
        field.base = Value::integer(10), field.result = Value::integer(1);
        auto& writer = field.chain.emplace_back();
        writer.mod = "overflow", writer.op.base_game = true, writer.op.mul = 1e18, writer.op.add = 1;
        writer.game_base = Value::integer(0), writer.after = field.result;
        const json doc = report_json(s, result, meta);
        const json* f = row(doc, "items", kLogs, "maxStack");
        CHECK(f && (*f)["writers"][0]["stacked"].is_string() &&
                  (*f)["writers"][0]["stacked"].get<std::string>().find("more than a whole-number field holds") != std::string::npos,
              "an overflowing hypothetical stack names its refusal reason");
        CHECK(f && (*f)["result"] == 1 && doc["refused"].empty(), "a refused hypothetical stack does not refuse the successful game-base edit");
    }

    // ---- the Gate (DESIGN 3.2-3.4, 7.1): writer rows say their generation, the base a relative op computed on, and with
    // "base": "game" the value the op would give on the value beneath (Conflicts shows both) ----
    json gen_doc;
    {
        ModInput old = mod("bigstacks", {batch(s, "bigstacks", "alter", R"([{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}}])")});
        ModInput fresh = mod("newstacks", {batch(s, "newstacks", "alter", R"([{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 2, "base": "game"}}])")});
        ModInput plus = mod("plusone", {batch(s, "plusone", "alter", R"([{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"add": 1}},
                                                                         {"registry": "items", "select": {"id": "game:material_t1_stone"}, "field": "maxStack", "op": 30}])")});
        fresh.generation = 1, plus.generation = 1;
        const Result g = compose(s, b, {pack}, {old, fresh, plus});
        gen_doc = report_json(s, g, meta);
        const json* f = row(gen_doc, "items", kLogs, "maxStack");
        CHECK(f && (*f)["writers"].size() == 4, "the Gate: four writers (the old pack, two generations of registry edits)");
        if (f && (*f)["writers"].size() == 4) {
            const json& w = (*f)["writers"];
            CHECK(!w[0].contains("generation") && !w[0].contains("base") && !w[1].contains("generation") && w[1].value("base", "") == "beneath" &&
                      w[1].value("value", 0) == 400,
                  "a generation-0 row has no generation member (absent = 0); its relative op stacked on the value beneath");
            CHECK(w[2].value("generation", 0) == 1 && w[2].value("base", "") == "game" && w[2].value("gameValue", 0) == 10 && w[2].value("value", 0) == 20 &&
                      w[2].value("stacked", 0) == 800,
                  "a \"base\": \"game\" row: generation 1, computed on the game's 10 (= 20), 800 had it stacked on the 400 beneath");
            CHECK(w[3].value("generation", 0) == 1 && w[3].value("base", "") == "beneath" && !w[3].contains("stacked") && w[3].value("value", 0) == 21,
                  "a generation-1 relative op stacks on the value beneath (no stacked member)");
        }
        const json* st = row(gen_doc, "items", kStone, "maxStack");
        CHECK(st && (*st)["writers"].size() == 1 && (*st)["writers"][0].value("generation", 0) == 1 && !(*st)["writers"][0].contains("base"),
              "an absolute set has no base member");
    }

    // ---- the Gate's members (DESIGN 7.1): from kiln.gate's report (its shape as gate_core.cpp writes it), kiln.gate.actions'
    // records and the declared registries' report; spliced into the stage's text ----
    json gate_doc;
    {
        const json g = json::parse(R"({"format":1,"gate":{"server":{"step":90,"turns":90,"queued":0,"holds":2,"journal":3,"journalDropped":0,"applied":5,"clamped":1,"refused":1,"dropped":0,"turnUsLast":12,"turnUsMax":40,"holdsUsLast":3,"holdLag":0,"holdChecks":180,"gameChanges":14,"frameReads":0,"frameOver":0},
            "prediction":{"step":0,"turns":0,"queued":0,"holds":0,"journal":0,"journalDropped":0,"applied":0,"clamped":0,"refused":0,"dropped":0,"turnUsLast":0,"turnUsMax":0,"holdsUsLast":0,"holdLag":0,"holdChecks":0,"gameChanges":0,"frameReads":0,"frameOver":0},
            "client":{"step":0,"turns":0,"queued":0,"holds":0,"journal":0,"journalDropped":0,"applied":0,"clamped":0,"refused":0,"dropped":0,"turnUsLast":0,"turnUsMax":0,"holdsUsLast":0,"holdLag":0,"holdChecks":0,"gameChanges":0,"frameReads":0,"frameOver":0}},
            "holdsEnabled":true,
            "owners":[{"who":"kiln.combat","mod":"kiln.combat","kind":"service","generation":1},{"who":"staminapin","mod":"staminapin","kind":"mod","generation":1},{"who":"oldheal","mod":"oldheal","kind":"mod","generation":0}],
            "instance":[{"registry":"creatureState","field":"attributes.stamina","keys":2,"gameChanges":14,"holdLag":0,"sample":["e:1.1","e:2.1"],
                         "writers":[{"who":"staminapin","kind":"hold:min","generation":1,"keys":2,"removal":"keep","cadence":"step"}]},
                        {"registry":"creatureState","field":"health","keys":1,"gameChanges":0,"holdLag":0,"sample":["e:1.1"],
                         "writers":[{"who":"oldheal","kind":"once","generation":0,"keys":1,"removal":"revert"},{"who":"kiln.combat","kind":"action","generation":1,"keys":1,"removal":"revert"}]}],
            "raw":[{"ref":"sym:game.server.tickRate","at":"addr:0x0","kind":"write","who":"nativetick","generation":0,"class":"data","covered":"worldState.timeScale","writes":3}],
            "events":[{"field":"impactEvents[event].damage","who":"e1","writes":2,"overridden":1,"overriddenBy":"e2"},{"field":"impactEvents[event].damage","who":"e2","writes":1,"overridden":0}],
            "actions":[{"action":"creatureState.heal","who":"m","count":1}],
            "sameTurn":[{"ref":"creatureState[e:1.1].health","winner":"b","loser":"a","won":50,"lost":40,"step":7}],
            "removed":[{"mod":"gone","ref":"creatureState[e:3.1].health","outcome":"reverted","step":80},
                       {"mod":"gone","ref":"creatureState[e:3.1].attributes.stamina","outcome":"released: drifted","who":"the game","step":80},
                       {"mod":"gone","ref":"worldState[world].time.scale","outcome":"kept","step":80},
                       {"mod":"gone","ref":"itemState[i:9].durability","outcome":"pending","step":81},
                       {"mod":"gone","ref":"itemState[i:8].durability","outcome":"uncertain","step":81},
                       {"mod":"failed","ref":"creatureState.health","outcome":"parked"},
                       {"mod":"gone","ref":"inventoryState[c:1].slots","outcome":"kept: the list before it is not known","step":82}],
            "refusals":[{"who":"x","token":"gate:range","space":"instance","count":3}],
            "loaders":[{"loader":"emf","how":"hosted","ownCode":"bestEffort","packages":["emf:big_stacks"]},{"loader":"shroudlink","how":"outside","bestEffort":true,"detail":"installed beside Kiln"}]})");
        const json actions = json::parse(R"({"actions":[{"action":"creatureState.damage","who":"oldcombat","calls":5,"noted":5,"refused":0,"pending":0,"lastStep":70,"slow":0,"maxUs":9},
                                                       {"action":"creatureState.damage","who":"newcombat","calls":2,"noted":0,"refused":1,"pending":0,"lastStep":71,"slow":0,"maxUs":4}],"recent":[]})");
        const json declared = json::parse(R"([{"registry":"mymod:quests","declaredBy":"mymod","source":"registries/quests.json","backend":"kiln","version":"1.0.0","fields":3,"entries":2,"provided":false}])");
        const json game_functions = json::parse(R"({
            "format": 1,
            "counts": {"registered": 2, "resolved": 2, "hooked": 1, "subscribers": 2, "overrides": 2, "conflicts": 1, "calls": 3, "faults": 0},
            "functions": [
                {"id": "ui.gameUiFrame", "stableId": 1, "displayName": "Game UI Frame", "symbol": "ui.gameUiFrame", "capability": "ui", "side": "client", "stability": "stable", "state": "hooked", "rva": "0x1000", "hooked": true, "calls": 3, "faults": 0, "subscribers": [{"owner": "mod.a", "phase": "override", "priority": 0, "label": "a"}, {"owner": "mod.b", "phase": "override", "priority": 0, "label": "b"}]},
                {"id": "ui.mapWidget", "stableId": 2, "displayName": "Map Widget", "symbol": "ui.mapWidget", "capability": "ui", "side": "client", "stability": "stable", "state": "resolved", "rva": "0x2000", "hooked": false, "calls": 0, "faults": 0, "subscribers": []}
            ],
            "conflicts": [
                {"function": "ui.gameUiFrame", "displayName": "Game UI Frame", "symbol": "ui.gameUiFrame", "kind": "override", "winner": "mod.b", "winnerLabel": "b", "losers": [{"owner": "mod.a", "label": "a"}]},
                {"function": "ui.mapWidget", "displayName": "Map Widget", "symbol": "ui.mapWidget", "kind": "override", "winner": "mod.d", "winnerLabel": "d", "losers": [{"owner": "mod.c", "label": "c"}]}
            ]
        })");
        GateInputs in;
        in.gate = g, in.actions = actions, in.declared = declared, in.game_functions = game_functions, in.written = "2026-11-29T12:00:00Z";
        const json m = gate_members(in);
        CHECK(m.contains("gate") && m["gate"].value("written", "") == "2026-11-29T12:00:00Z" && m["gate"]["worlds"]["server"].value("holds", 0) == 2 &&
                  m["gate"].value("holdsEnabled", false) && m["gate"]["owners"].size() == 3,
              "gate: when it was read, the worlds' turn counters, the holds switch and the owners with their generation");
        const json& c = m["gate"]["counts"];
        CHECK(c.value("holds", 0) == 2 && c.value("holdMods", 0) == 1 && c.value("once", 0) == 1 && c.value("reverted", 0) == 1 && c.value("drifted", 0) == 1 &&
                  c.value("kept", 0) == 2 && c.value("pending", 0) == 1 && c.value("uncertain", 0) == 1 && c.value("parked", 0) == 1 && c.value("bestEffort", 0) == 2 &&
                  c.value("raw", 0) == 1 && c.value("sameTurn", 0) == 1,
              "gate.counts: holds (and by how many mods), once writes, every removal outcome, best-effort loaders, raw rows, same-turn lines");
        bool rem = false, kept_why = false;
        for (const json& r : m["gate"]["removals"]) {
            rem = rem || (r.value("ref", "") == "creatureState[e:3.1].attributes.stamina" && r.value("outcome", "") == "drifted" && r.value("detail", "") == "released" &&
                          r.value("who", "") == "the game");
            kept_why = kept_why || (r.value("outcome", "") == "kept" && r.value("detail", "") == "the list before it is not known");
        }
        CHECK(rem && kept_why, "gate.removals: the outcome word apart from the Gate's detail (\"released: drifted\", \"kept: <why>\")");
        CHECK(m["instance"].size() == 2 && m["instance"][0]["writers"][0].value("kind", "") == "hold:min" && m["instance"][0]["writers"][0].value("cadence", "") == "step" &&
                  m["instance"][0]["writers"][0].value("removal", "") == "keep" && m["instance"][0].value("gameChanges", 0) == 14,
              "instance: rows per (registry, field) with each writer's kind, cadence, generation and removal choice");
        CHECK(m["raw"].size() == 1 && m["raw"][0].value("covered", "") == "worldState.timeScale" && m["raw"][0].value("class", "") == "data", "raw: the raw tier's rows");
        CHECK(m["events"].size() == 1 && m["events"][0].value("event", "") == "impactEvents" && m["events"][0].value("field", "") == "damage" &&
                  m["events"][0]["writers"].size() == 2 && m["events"][0]["writers"][0].value("overriddenBy", "") == "e2",
              "events: one row per event kind and field, the mods that write it, who overrode whom");
        CHECK(m["actions"].size() == 1 && m["actions"][0].value("action", "") == "creatureState.damage" && m["actions"][0]["writers"].size() == 2 &&
                  m["actions"][0]["writers"][0].value("noted", 0) == 5,
              "actions: from kiln.gate.actions' records (per action, the mods that call it; noted calls of old APIs counted)");
        CHECK(m["loaders"].size() == 2 && m["declared"].size() == 1 && m["declared"][0].value("registry", "") == "mymod:quests", "loaders and declared registries as given");
        CHECK(m.contains("gameFunctions") && m["gameFunctions"].value("format", 0) == 1 &&
                  m["gameFunctions"]["counts"].value("conflicts", 0) == 1 &&
                  m["gameFunctions"]["functions"].size() == 2 && m["gameFunctions"]["conflicts"].size() == 2 &&
                  m["gameFunctions"]["conflicts"][0].value("winner", "") == "mod.b",
              "gameFunctions: report counts, functions and conflicts propagated");
        GateInputs older = in;
        older.actions = nullptr;
        const json mo = gate_members(older);
        CHECK(mo["actions"].size() == 1 && mo["actions"][0].value("action", "") == "creatureState.heal" && mo["actions"][0]["writers"][0].value("calls", 0) == 1,
              "actions without kiln.gate.actions: the Gate's own queued counts");
        CHECK(gate_members(GateInputs{}).empty(), "no kiln.gate, no declared registry: no members");
        GateCaps small;
        small.rows = 1;
        const json cut = gate_members(in, small);
        CHECK(cut["gate"]["removals"].size() == 1 && cut["gate"]["truncated"].value("removals", 0) == 6 && cut["instance"].size() == 1 &&
                  cut["gate"]["truncated"].value("instance", 0) == 1 && cut["gate"]["counts"].value("kept", 0) == 2,
              "caps: rows cut and counted under gate.truncated, counts over every row");
        CHECK(cut.contains("gameFunctions") && cut["gameFunctions"]["functions"].size() == 1 &&
                  cut["gameFunctions"]["conflicts"].size() == 1 &&
                  cut["gameFunctions"]["truncated"].value("functions", 0) == 1 &&
                  cut["gameFunctions"]["truncated"].value("conflicts", 0) == 1,
              "caps: gameFunctions functions and conflicts cut and counted under gameFunctions.truncated");
        GateInputs later = in;
        later.written = "2026-11-29T12:00:05Z";
        later.gate["gate"]["server"]["turns"] = 95;
        CHECK(gate_members_key(gate_members(later)) == gate_members_key(m), "the refresh key leaves out the read time and the turn counters");
        later.gate["instance"][0]["keys"] = 3;
        CHECK(gate_members_key(gate_members(later)) != gate_members_key(m), "the refresh key moves with a row");
        GateInputs gf_changed = in;
        gf_changed.game_functions["counts"]["conflicts"] = 2;
        CHECK(gate_members_key(gate_members(gf_changed)) != gate_members_key(m), "the refresh key moves when gameFunctions changes");
        CHECK(removal_outcome("removed: kept") == std::make_pair(std::string("kept"), std::string("removed")) &&
                  removal_outcome("dropped: the key names nothing now") == std::make_pair(std::string("dropped"), std::string("the key names nothing now")) &&
                  removal_outcome("something else") == std::make_pair(std::string("other"), std::string("something else")),
              "removal_outcome: word and detail either way round; an unknown text is other");
        // the splice: before the last brace, members in order, the stage's text untouched
        const std::string text = report_json(s, r, meta).dump(1);
        const std::string spliced = splice_members(text, m);
        gate_doc = json::parse(spliced, nullptr, false);
        CHECK(!gate_doc.is_discarded() && gate_doc.contains("gate") && gate_doc.contains("declared") && gate_doc.contains("gameFunctions") &&
                  gate_doc["gameFunctions"]["conflicts"][0].value("function", "") == "ui.gameUiFrame" &&
                  gate_doc["fields"] == doc["fields"] &&
                  spliced.compare(0, text.find_last_of('}'), text, 0, text.find_last_of('}')) == 0,
              "splice_members: the members after the stage's own, its text unchanged before them");
        CHECK(splice_members(text, json::object()) == text && splice_members("no brace", m) == "no brace", "splice_members: nothing to add or no brace: as it is");
    }

    // ---- review-gate-g14: the refresh writes the file again from the stage text the file got (GateRefresh), never reading the
    // stage's report again, parsing it or dumping it (it can be megabytes; the members change every 5 s while a world plays:
    // event and action counts, the game's changes under a hold) ----
    {
        {
            GateRefresh dflt;  // 0.2.0-dev.32.37 (HTR): about 1 MB written every 5 s competed with the game's streaming
            CHECK(dflt.look(0) && !dflt.look(59999) && dflt.look(60000), "refresh: by default the tick looks at most once a minute");
        }
        GateRefresh f(5000);
        CHECK(f.look(0) && !f.look(4999) && f.look(5000), "refresh: the tick looks at most every 5 s");
        f.posted();
        CHECK(!f.look(20000), "refresh: no look while a refresh waits");
        f.done();
        CHECK(f.look(20000), "refresh: looks again once it ran");
        CHECK(!f.stale("k1"), "refresh: before the file is written, nothing to write again");
        const auto stage = std::make_shared<const std::string>(report_json(s, r, meta).dump(1));
        f.written(stage, "k1");
        CHECK(!f.stale("k1"), "refresh: the file has these members: no write");
        const auto again = f.stale("k2");
        CHECK(again && again.get() == stage.get(), "refresh: other members: the stage text the file got, as it is (not read again, not parsed)");
        f.written(again, "k2");
        CHECK(!f.stale("k2"), "refresh: written, the file has them");
    }

    {
        ReportWriter writer;
        std::promise<void> busy, release;
        auto released = release.get_future().share();
        int stages = 0;
        int stages_before_plan = -1;
        std::function<void()> stage = [&] {
            if (++stages < 8) writer.post(stage);
        };
        writer.post([&] { busy.set_value(); released.wait(); });
        busy.get_future().wait();
        writer.post(stage);
        writer.post([&] { stages_before_plan = stages; }, ReportWriter::Job::Plan);
        release.set_value();
        writer.wait_idle();
        CHECK(stages_before_plan == 1 && stages == 8, "continuous stage publishes cannot starve a queued plan");
    }

    {
        ReportWriter writer;
        std::promise<void> busy, release;
        auto released = release.get_future().share();
        std::vector<std::string> jobs;
        writer.post([&] { busy.set_value(); released.wait(); });
        busy.get_future().wait();
        writer.post([&] { jobs.push_back("old stage"); });
        GateRefresh state;
        const auto named = std::make_shared<const std::string>(R"({"fields":[{"displayName":"Logs"}]})");
        writer.post([&] {
            jobs.push_back(state.latest_stage() == named ? "assets with names" : "assets lost names");
        }, ReportWriter::Job::Assets);
        writer.post([&] { jobs.push_back("plan"); }, ReportWriter::Job::Plan);
        writer.post([&] { state.written(named, "old"); jobs.push_back("stage with names"); });
        writer.post([&] { jobs.push_back("gate"); }, ReportWriter::Job::Gate);
        release.set_value();
        writer.wait_idle();
        CHECK((jobs == std::vector<std::string>{"stage with names", "assets with names", "plan", "gate"}),
              "an asset or Gate refresh cannot displace the newest stage report or each other");
    }

    {
        const json bare = {{"format", 1}, {"fields", json::array({{{"registry", "items"}, {"id", kLogs}}})}};
        const json extra = {{"assets", {{"text", std::string(64, 'x')}}}};
        const std::string old_file = splice_members(bare.dump(1), extra);
        json named = bare;
        add_names(named, [](const auto&, const auto&, std::string* name, std::string* src) {
            *name = std::string(130, '\\');
            *src = "mod";
            return true;
        });
        const std::string full_file = splice_members(named.dump(1), extra);
        const auto fitted = fit_report_names(full_file, old_file.size());
        CHECK(fitted.size() <= old_file.size() && json::parse(fitted) == json::parse(old_file),
              "an escaped name must not make a report unreadable after the asset section is added");
        const auto compact_size = json::parse(full_file).dump().size();
        const auto exact = fit_report_names(full_file, compact_size);
        CHECK(exact.size() == compact_size && json::parse(exact) == json::parse(full_file),
              "an exactly fitting compact report keeps its names");
        CHECK(fit_report_names(full_file, full_file.size()) == full_file, "a fitting report keeps its formatting and names");
        CHECK(fit_report_names(full_file, 1) == full_file, "an already oversized report keeps all rows for file readers");
    }

    {
        const char partial[] = {'A', '\0', '\0', '\0'};
        const char unterminated[] = {'A', 'B', 'C', 'D'};
        const char valid[] = "Café";
        CHECK(!complete_name(partial, sizeof partial, 3) && !complete_name(unterminated, sizeof unterminated, 3),
              "the callback's claimed name is fully written and NUL terminated");
        CHECK(complete_name(valid, sizeof valid, sizeof valid - 1), "a complete UTF-8 name is accepted");
    }

    // ---- the refresh's cost (DESIGN 9.1; printed, loosely bounded: an ASan build): the Gate's members of a report with 10,000
    // held instance keys over 2,000 fields, 1,024 removals and 500 raw rows, converted, keyed and spliced (the report writer's
    // thread every 5 s at most while they change; the tick only reads a clock) ----
    {
        json g = json::parse(R"({"format":1,"gate":{"server":{"step":1,"turns":1,"holds":10000}},"holdsEnabled":true,"owners":[],"instance":[],"raw":[],
                                "events":[],"actions":[],"sameTurn":[],"removed":[],"refusals":[],"loaders":[]})");
        for (int i = 0; i < 2000; ++i)
            g["instance"].push_back({{"registry", "creatureState"}, {"field", "f" + std::to_string(i)}, {"keys", 5}, {"gameChanges", 3}, {"holdLag", 0},
                                     {"sample", json::array({"e:1.1", "e:2.1", "e:3.1", "e:4.1", "e:5.1"})},
                                     {"writers", json::array({json{{"who", "m" + std::to_string(i % 40)}, {"kind", "hold:min"}, {"generation", 1}, {"keys", 5}, {"removal", "revert"}, {"cadence", "step"}}})}});
        for (int i = 0; i < 1024; ++i) g["removed"].push_back({{"mod", "gone"}, {"ref", "creatureState[e:" + std::to_string(i) + ".1].health"}, {"outcome", "released: reverted"}, {"step", i}});
        for (int i = 0; i < 500; ++i) g["raw"].push_back({{"ref", "sym:x" + std::to_string(i)}, {"kind", "write"}, {"who", "n"}, {"generation", 0}, {"class", "data"}});
        GateInputs big;
        big.gate = std::move(g), big.written = "2026-11-29T12:00:00Z";
        const std::string text = report_json(s, r, meta).dump(1);
        const auto t0 = std::chrono::steady_clock::now();
        const json m = gate_members(big);
        const std::string key = gate_members_key(m);
        const std::string out = splice_members(text, m);
        const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        std::printf("gate members' refresh: %.1f ms for 2,000 instance rows (10,000 keys), 1,024 removals, 500 raw rows (%zu KiB spliced)\n", ms, out.size() / 1024);
        CHECK(m["instance"].size() == 2000 && m["gate"]["counts"].value("released", 0) == 0 && m["gate"]["counts"].value("reverted", 0) == 1024 && ms < 5000,
              "the refresh's conversion of a large Gate report: every row, counted, within 5 s even in an ASan build");
        (void)key;
    }

    // ---- kiln.registry status(): report (dev.32) only for a caller whose struct has it; a v1 caller's 40 bytes, never more ----
    {
        StatusValues v;
        v.phase = 2, v.generation = 3, v.edits = 4, v.refused = 1, v.conflicts = 2, v.report = 17;
        unsigned char buf[64];
        std::memset(buf, 0xAB, sizeof buf);
        auto* st = reinterpret_cast<KilnRegistryStatus*>(buf);
        st->size = KILN_REGISTRY_STATUS_SIZE_V1;
        bool guard = true;
        CHECK(fill_status(st, v) == KILN_OK && st->size == 40 && st->generation == 3 && st->refused == 1, "status: a v1 caller (size 40) gets the v1 members");
        for (size_t i = 40; i < sizeof buf; ++i) guard = guard && buf[i] == 0xAB;
        CHECK(guard, "status: nothing is written past a v1 caller's 40 bytes (the report member's place keeps the caller's bytes)");
        KilnRegistryStatus now{};
        now.size = sizeof now;
        CHECK(fill_status(&now, v) == KILN_OK && now.size == 48 && now.report == 17 && now.world == KILN_WORLD_KINDS, "status: a dev.32 caller (size 48) also gets report");
        KilnRegistryStatus small{};
        small.size = 32;
        CHECK(fill_status(&small, v) == KILN_ERR_INVALID_ARGUMENT, "status: a size under 40 is refused");
    }

    // ---- names (dev.32, owner 11-29 option A): the file's rows name their entries (kiln.registry set_names; the launcher shows
    // the name, the id on a hover). add_names asks once per entry; a row whose entry has no name stays as it was ----
    json named = doc;
    {
        std::map<std::string, int> asked;
        const NameFn names = [&](const std::string& reg, const std::string& id, std::string* name, std::string* source) -> bool {
            ++asked[reg + "|" + id];
            if (id == kStone) return false;                                       // no name (the callback said so, or failed)
            if (id == "game:nothing") throw std::runtime_error("a name that throws");  // never reaches the writer
            if (id == kSword) return *name = "", *source = "game", true;          // an empty name is no name
            if (id == "blades:edge") return *name = "Keen Edge", *source = "mod", true;
            if (id == kLogs) return *name = "Wood Logs (T1)", *source = "game", true;
            return *name = "Balance", *source = "derived", true;
        };
        add_names(named, names);
        size_t rows = 0, with = 0;
        bool right = true;
        for (const char* list : {"fields", "conflicts", "refused", "added", "removed"})
            for (const json& x : named[list]) {
                if (!x.contains("id")) continue;
                ++rows;
                const std::string id = x.value("id", "");
                const bool has = x.contains("displayName");
                with += has;
                if (id == kLogs) right = right && x.value("displayName", "") == "Wood Logs (T1)" && x.value("displayNameSource", "") == "game";
                else if (id == "blades:edge") right = right && x.value("displayName", "") == "Keen Edge" && x.value("displayNameSource", "") == "mod";
                else if (id == "game:balance") right = right && x.value("displayName", "") == "Balance" && x.value("displayNameSource", "") == "derived";
                else right = right && !has && !x.contains("displayNameSource");  // kStone, kSword, game:nothing: no name
            }
        CHECK(right && rows > with && with > 0, "names: each row with an entry gets its name and source; one without a name stays as it was");
        bool once = !asked.empty();
        for (const auto& [k, n] : asked) once = once && n == 1;
        CHECK(once && asked.count("items|" + kLogs) && asked.count("balance|game:balance") && asked.count("items|blades:edge") && asked.count("items|game:nothing"),
              "names: asked once per entry, though several rows (a field, a conflict line, a refusal, an added entry) name it");
        CHECK(named["fields"].size() == doc["fields"].size() && named["counts"] == doc["counts"] && !doc["fields"][0].contains("displayName"),
              "names: rows only gain the two members; report_json's own document has none (kiln.registry's report_json text)");
        // 32.37 lane G review: an entry a mod added is named from its own name text, else its like entry's name (a copy of a copy:
        // that one's), as its DisplayName names it once the world has it; an older front-end's entry keeps the callback's name
        json adds = {{"added", json::array({
            {{"registry", "items"}, {"id", "m:lance"}, {"like", kLogs}, {"source", "m"}, {"texts", {{"name", {{"*", "Frost Lance"}, {"de", "Frostlanze"}}}}}},
            {{"registry", "items"}, {"id", "m:german"}, {"like", kLogs}, {"source", "m"}, {"texts", {{"name", {{"de", "Eislanze"}}}}}},
            {{"registry", "items"}, {"id", "m:english"}, {"like", kLogs}, {"source", "m"}, {"texts", {{"name", {{"de", "Eis"}, {"en", "Ice"}}}}}},
            {{"registry", "items"}, {"id", "m:plain"}, {"like", kLogs}, {"source", "m"}},
            {{"registry", "items"}, {"id", "m:plainer"}, {"like", "m:plain"}, {"source", "m"}},
            {{"registry", "items"}, {"id", "m:described"}, {"like", "m:lance"}, {"source", "m"}, {"texts", {{"description", {{"*", "Cold."}}}}}},
            {{"registry", "items"}, {"id", "m:unknown"}, {"like", "game:nothing_known"}, {"source", "m"}},
            {{"registry", "items"}, {"id", "m:loop_a"}, {"like", "m:loop_b"}, {"source", "m"}},
            {{"registry", "items"}, {"id", "m:loop_b"}, {"like", "m:loop_a"}, {"source", "m"}},
            {{"registry", "items"}, {"id", "blk:sword"}, {"like", kLogs}, {"source", "front-end:block"}}})},
            {"fields", json::array({{{"registry", "items"}, {"id", "m:plain"}, {"field", "maxStack"}}})}};
        std::map<std::string, int> asked2;
        add_names(adds, [&](const std::string&, const std::string& id, std::string* name, std::string* src) -> bool {
            ++asked2[id];
            if (id == kLogs) return *name = "Wood Logs", *src = "catalog", true;
            if (id == "game:nothing_known") return false;
            return *name = "Derived " + id, *src = "derived", true;  // before the world: a name made from the id
        });
        auto named_as = [&](const char* list, size_t i) { return adds[list][i].value("displayName", "") + "|" + adds[list][i].value("displayNameSource", ""); };
        CHECK(named_as("added", 0) == "Frost Lance|mod", ("names: an added entry's own name (every language's): " + named_as("added", 0)).c_str());
        CHECK(named_as("added", 1) == "Eislanze|mod", ("names: named in one language only: that one: " + named_as("added", 1)).c_str());
        CHECK(named_as("added", 2) == "Ice|mod", ("names: English before the others: " + named_as("added", 2)).c_str());
        CHECK(named_as("added", 3) == "Wood Logs|catalog" && named_as("fields", 0) == "Wood Logs|catalog",
              ("names: an unnamed one is named as its like entry (every row of it): " + named_as("added", 3)).c_str());
        CHECK(named_as("added", 4) == "Wood Logs|catalog", ("names: a copy of an unnamed copy: the first like's: " + named_as("added", 4)).c_str());
        CHECK(named_as("added", 5) == "Frost Lance|mod", ("names: a copy with a description only: its like's name: " + named_as("added", 5)).c_str());
        CHECK(named_as("added", 6) == "Derived m:unknown|derived", ("names: a like without a name: the callback's own: " + named_as("added", 6)).c_str());
        CHECK(adds["added"][7].contains("displayName") && adds["added"][8].contains("displayName"), "names: a cycle of likes ends (the callback's)");
        CHECK(named_as("added", 9) == "Derived blk:sword|derived", ("names: an older front-end's entry keeps the callback's: " + named_as("added", 9)).c_str());
        bool once2 = true;
        for (const auto& [k, n] : asked2) once2 = once2 && n == 1;
        CHECK(once2 && !asked2.count("m:lance") && asked2.count(kLogs), "names: still asked once per entry, never for one named by its text");
        json same = doc;
        add_names(same, NameFn{});
        CHECK(same == doc, "names: no callback: the document as it was");
        CHECK(std::string(name_source_word(KILN_REGISTRY_NAME_DERIVED)) == "derived" && std::string(name_source_word(KILN_REGISTRY_NAME_GAME)) == "game" &&
                  std::string(name_source_word(KILN_REGISTRY_NAME_CATALOG)) == "catalog" && std::string(name_source_word(KILN_REGISTRY_NAME_MOD)) == "mod" &&
                  name_source_word(4) == nullptr,
              "names: the source words of kiln_registry.h's tags; another number is none");
    }

    if (argc > 1) {
        std::ofstream names_out(std::string(argv[1]) + ".names.json");
        names_out << named.dump(2) << "\n";
        std::ofstream gate_out(std::string(argv[1]) + ".gate.json");
        gate_out << gate_doc.dump(2) << "\n";
        std::ofstream gen_out(std::string(argv[1]) + ".generation.json");
        gen_out << gen_doc.dump(2) << "\n";
        std::ofstream out(argv[1]);
        out << doc.dump(2) << "\n";
        std::ofstream raw_out(std::string(argv[1]) + ".rawmap.json");
        raw_out << rawmap_doc.dump(2) << "\n";
    }
    std::printf("registry-report-test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
