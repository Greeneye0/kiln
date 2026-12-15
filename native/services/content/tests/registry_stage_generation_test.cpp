// SPDX-License-Identifier: MIT
// Host test (the Gate, DESIGN 3.2-3.3): the registry stage partitioned by the generation of each mod. compose() runs every mod's
// add in load order (an entry is a definition: review of G2), then every generation-0 mod's alter and final exactly as before the
// Gate, then every generation-1 mod's alter and final over that result, each in load order (owner answer Q1: a new mod's layer
// lies above every old one, whatever the load order); every
// Registry row carries its mod's generation, which the live back-end uses to pick the store's band. Then the stage's order rows
// ("gate": 0 | 1 from Kiln.Host), the folder-order fallback's kiln.mod.json signals and the shared detection cases
// (gate_generation_cases.json, also read by Kiln.Host.Tests and kiln-manage's tests).
#include <chrono>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <string>

#include "kiln_boot_collector.hpp"
#include "../registry/compose.h"
#include "../registry/stage_generation.h"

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
    items.name = "items";
    FieldSpec ms;
    ms.name = "maxStack", ms.type = FieldType::Int, ms.min = 1, ms.max = 65535, ms.applies = Applies::WorldLoad;
    items.fields[ms.name] = ms;
    s.registries["items"] = items;
    return s;
}
static const std::string logs = "game:material_t1_wood_logs";
static BaseModel base() {
    BaseModel b;
    BaseModel::Entry e;
    e.id = logs;
    e.fields["maxStack"] = Value::integer(250);
    e.traits = {"material"};
    b.registries["items"] = {e};
    return b;
}
static Batch batch(const Schema& s, const std::string& mod, const std::string& stage, const std::string& edits) {
    Batch b;
    std::vector<Refusal> r;
    std::string err;
    if (!parse_batch(R"({"ir": 1, "mod": ")" + mod + R"(", "stage": ")" + stage + R"(", "source": "content/t.json", "edits": )" + edits + "}", s, &b, &r, &err))
        std::printf("batch: %s\n", err.c_str());
    for (const Refusal& x : r) std::printf("unexpected refusal %s #%u: %s\n", x.mod.c_str(), x.n, x.reason.c_str());
    return b;
}
static ModInput mod(const std::string& id, uint8_t gen, std::vector<Batch> batches) {
    ModInput m;
    m.id = id, m.generation = gen, m.batches = std::move(batches);
    return m;
}
static std::string set(int v) { return R"([{"registry": "items", "select": {"id": ")" + logs + R"("}, "field": "maxStack", "op": )" + std::to_string(v) + "}]"; }
static const char* kBigStacks = R"([{"registry": "items", "select": {"id": "game:material_*"}, "field": "maxStack", "op": {"mul": 4, "max": 9999, "raiseOnly": true}}])";
static Value result(const Result& r) {
    const auto it = r.fields.find({"items", logs, "maxStack"});
    return it == r.fields.end() ? Value{} : it->second.result;
}
static const FieldOutcome* outcome(const Result& r) {
    const auto it = r.fields.find({"items", logs, "maxStack"});
    return it == r.fields.end() ? nullptr : &it->second;
}

static void compose_partition() {
    const Schema s = schema();
    const BaseModel b = base();
    // D09. Raising an API floor may silently change the data-only default. The migration
    // tool freezes the earlier signal. Compare restart composition with the running one.
    {
        auto compose_with = [&](int generation) {
            return compose(s, b, {}, {mod("first", generation, {batch(s, "first", "alter", set(100))}),
                                      mod("second", 0, {batch(s, "second", "alter", set(200))})});
        };
        const int frozen = gate::manifest_generation(R"({"id":"first","version":"1","apiVersion":"0.2"})");
        const int pinned = gate::manifest_generation(R"({"id":"first","version":"1","apiVersion":"=0.2.63-libraries.1","gate":0})");
        const int changed = gate::manifest_generation(R"({"id":"first","version":"1","apiVersion":"=0.2.63-libraries.1","gate":1})");
        CHECK(result(compose_with(frozen)).as_double() == 200, "before migration and while running the frozen generation");
        CHECK(result(compose_with(pinned)).as_double() == 200, "a pinned legacy API migration keeps the second writer");
        const auto restarted = compose_with(changed);
        CHECK(result(restarted).as_double() == 100 && outcome(restarted)->winner == "first",
              "after a deliberate Gate change the first pack composes last");
    }
    // a set of old mods only: the same result and rows, every row generation 0
    {
        std::vector<ModInput> in = {mod("registry-mixed-test", 0, {batch(s, "registry-mixed-test", "alter", set(2000))}),
                                    mod("bigstacks", 0, {batch(s, "bigstacks", "alter", kBigStacks)})};
        const Result r = compose(s, b, {}, in);
        CHECK(result(r).as_double() == 8000, "two old registry mods: relative ops stack in load order, as before the Gate");
        bool all0 = true;
        for (const ChainRow& row : outcome(r)->chain) all0 = all0 && row.generation == 0;
        CHECK(all0, "an old set's rows are generation 0");
        std::swap(in[0], in[1]);
        CHECK(compose(s, b, {}, in).fields.at({"items", logs, "maxStack"}).result.as_double() == 2000, "and the later absolute wins, as before");
    }
    // DESIGN 3.4: BigStacks built for the Gate earlier in load order than an old registry pack of 2000: 2000, then x4
    {
        const std::vector<ModInput> in = {mod("bigstacks", 1, {batch(s, "bigstacks", "alter", kBigStacks)}),
                                          mod("registry-mixed-test", 0, {batch(s, "registry-mixed-test", "alter", set(2000))})};
        const Result r = compose(s, b, {}, in);
        CHECK(result(r).as_double() == 8000, "a generation-1 relative op stacks on the old stack's value, whatever the load order");
        const FieldOutcome* fo = outcome(r);
        CHECK(fo && fo->chain.size() == 2 && fo->chain[0].mod == "registry-mixed-test" && fo->chain[0].generation == 0 &&
                  fo->chain[1].mod == "bigstacks" && fo->chain[1].generation == 1,
              "the old row first, the new row above it, each with its generation");
        CHECK(fo && fo->winner == "bigstacks", "the generation-1 mod wrote the result last");
    }
    // a new absolute earlier in load order than an old absolute: the new one wins (Q1), and the line says it
    {
        const std::vector<ModInput> in = {mod("newmod", 1, {batch(s, "newmod", "alter", set(2000))}),
                                          mod("oldmod", 0, {batch(s, "oldmod", "alter", set(500))})};
        const Result r = compose(s, b, {}, in);
        CHECK(result(r).as_double() == 2000, "generation 1 above generation 0");
        bool line = false;
        for (const Line& l : r.lines) line = line || (l.kind == LineKind::Overridden && l.winner == "newmod" && l.loser == "oldmod");
        CHECK(line, "an overridden line names the new mod over the old");
    }
    // two new mods: one order, the registry's rules (a pack of 2000 earlier, BigStacks x4 later: 8000)
    {
        const std::vector<ModInput> in = {mod("pack2000", 1, {batch(s, "pack2000", "alter", set(2000))}),
                                          mod("bigstacks", 1, {batch(s, "bigstacks", "alter", kBigStacks)})};
        CHECK(compose(s, b, {}, in).fields.at({"items", logs, "maxStack"}).result.as_double() == 8000, "two new mods stack in load order");
    }
    // an old mod's final runs before a new mod's alter
    {
        const std::vector<ModInput> in = {mod("newmod", 1, {batch(s, "newmod", "alter", R"([{"registry": "items", "select": {"id": ")" + logs + R"("}, "field": "maxStack", "op": {"mul": 2}}])")}),
                                          mod("oldmod", 0, {batch(s, "oldmod", "final", set(300))})};
        CHECK(compose(s, b, {}, in).fields.at({"items", logs, "maxStack"}).result.as_double() == 600, "x2 over an old final's 300");
    }
    // an old mod's exclusive claim still holds against a new mod's later edit
    {
        const std::vector<ModInput> in = {mod("newmod", 1, {batch(s, "newmod", "alter", set(400))}),
                                          mod("oldmod", 0, {batch(s, "oldmod", "alter", R"([{"registry": "items", "select": {"id": ")" + logs + R"("}, "field": "maxStack", "op": 300, "exclusive": true}])")})};
        const Result r = compose(s, b, {}, in);
        CHECK(result(r).as_double() == 300, "the exclusive claim keeps the field");
        CHECK(!r.refused.empty() && r.refused[0].mod == "newmod", "the later (generation-1) edit is refused, named");
    }
    // a new mod's entry: added with every mod's adds, its constructor values its own
    {
        Schema s2 = s;
        s2.registries["items"].add = true;
        const std::vector<ModInput> in = {
            mod("newmod", 1, {batch(s2, "newmod", "add", R"([{"registry": "items", "entry": "add", "id": "newmod:planks", "like": ")" + logs + R"(", "fields": {"maxStack": 40}}])")}),
            mod("oldmod", 0, {batch(s2, "oldmod", "alter", set(500))})};
        const Result r = compose(s2, b, {}, in);
        const auto d = r.definitions.find({"items", "newmod:planks"});
        CHECK(d != r.definitions.end() && d->second.mod == "newmod", "the new mod's entry is defined");
        CHECK(d != r.definitions.end() && d->second.constructor_values.count("maxStack") && d->second.constructor_values.at("maxStack").as_double() == 40,
              "its constructor values are its own add's");
        const auto pl = r.fields.find({"items", "newmod:planks", "maxStack"});
        // review of G2: the add's rows are the entry's own values, the base both stacks build on (generation 0 rows: below every layer)
        CHECK(pl != r.fields.end() && !pl->second.chain.empty() && pl->second.chain.back().generation == 0 && pl->second.chain.back().mod == "newmod",
              "its add's rows are its own values, in the old stack's place (generation 0)");
        CHECK(result(r).as_double() == 500, "the old mod's edit stands");
    }
    // review of G2: an entry is a definition, not a layer. Every mod's adds run first, in load order, as before the Gate: an old
    // addon that depends on a library rebuilt for the Gate still edits the library's entries (the generation passes ran the old
    // addon's alter before the library's add and refused it, "no entry"), and a like-copy is the entry as the add stage sees it
    {
        Schema s2 = s;
        s2.registries["items"].add = true;
        const std::string planks = R"([{"registry": "items", "entry": "add", "id": "lib:planks", "like": ")" + logs + R"(", "fields": {"maxStack": 40}}])";
        const std::string twice = R"([{"registry": "items", "select": {"id": "lib:planks"}, "field": "maxStack", "op": {"mul": 2}}])";
        const std::vector<ModInput> in = {mod("lib", 1, {batch(s2, "lib", "add", planks)}), mod("addon", 0, {batch(s2, "addon", "alter", twice)})};
        const Result r = compose(s2, b, {}, in);
        CHECK(r.refused.empty(), ("an old addon's edit of a new library's entry is not refused" + (r.refused.empty() ? std::string() : ": " + r.refused[0].reason)).c_str());
        const auto pl = r.fields.find({"items", "lib:planks", "maxStack"});
        CHECK(pl != r.fields.end() && pl->second.result.as_double() == 80, "the old addon's x2 on the entry's 40, as before the Gate");
        // the add's row is the entry's definition: the base both stacks build on, so the live back-end binds it below every layer
        bool add_row_base = false, addon_row = false;
        if (pl != r.fields.end())
            for (const ChainRow& row : pl->second.chain) {
                if (row.stage == Stage::Add) add_row_base = row.mod == "lib" && row.generation == 0;
                if (row.mod == "addon") addon_row = row.generation == 0 && add_row_base;
            }
        CHECK(add_row_base && addon_row, "the add's row comes first and lies in the old stack (the entry's own value), the addon's over it");
        // a new mod's later alter of its own entry still stacks above the old addon's
        const std::string plus = R"([{"registry": "items", "select": {"id": "lib:planks"}, "field": "maxStack", "op": {"add": 5}}])";
        const std::vector<ModInput> in2 = {mod("lib", 1, {batch(s2, "lib", "add", planks), batch(s2, "lib", "alter", plus)}),
                                           mod("addon", 0, {batch(s2, "addon", "alter", twice)})};
        const Result r2 = compose(s2, b, {}, in2);
        const auto pl2 = r2.fields.find({"items", "lib:planks", "maxStack"});
        CHECK(pl2 != r2.fields.end() && pl2->second.result.as_double() == 85, "the library's +5 (generation 1) over the addon's 80: 85");
        // like: the entry as the add stage sees it, before any mod's alter (an old mod's 500 on logs is not copied into the clone)
        const std::string bare = R"([{"registry": "items", "entry": "add", "id": "lib:planks", "like": ")" + logs + R"("}])";
        const std::vector<ModInput> in3 = {mod("oldmod", 0, {batch(s2, "oldmod", "alter", set(500))}), mod("lib", 1, {batch(s2, "lib", "add", bare)})};
        const Result r3 = compose(s2, b, {}, in3);
        const auto d3 = r3.definitions.find({"items", "lib:planks"});
        CHECK(d3 != r3.definitions.end() && d3->second.constructor_values.count("maxStack") && d3->second.constructor_values.at("maxStack").as_double() == 250,
              "a like-copy takes the like entry's value at the add stage (250), as before the Gate");
        CHECK(result(r3).as_double() == 500, "and the old mod's 500 stays on logs");
    }
}

// "base": "game" (DESIGN 3.2): a relative op on the game's value, its result still in load order
static void base_game() {
    const Schema s = schema();
    const BaseModel b = base();
    {
        Batch x;
        std::vector<Refusal> r;
        std::string err;
        parse_batch(std::string(R"({"ir": 1, "mod": "m", "stage": "alter", "source": "t", "edits": [
            {"registry": "items", "select": {"id": "x"}, "field": "maxStack", "op": {"mul": 4, "base": "game"}},
            {"registry": "items", "select": {"id": "x"}, "field": "maxStack", "op": {"base": "game"}},
            {"registry": "items", "select": {"id": "x"}, "field": "maxStack", "op": {"mul": 4, "base": "beneath"}},
            {"registry": "items", "select": {"id": "x"}, "field": "maxStack", "op": {"set": 5, "base": "game"}}]})"), s, &x, &r, &err);
        CHECK(x.edits.size() == 1 && x.edits[0].op.base_game, "IR: base game with a relative op");
        CHECK(x.edits.size() == 1 && x.edits[0].op.to_json().value("base", "") == "game", "IR: it round-trips");
        CHECK(r.size() == 3, "IR: base alone, another base, and base beside set are refused");
        bool alone = false, other = false;
        for (const Refusal& f : r) alone = alone || f.reason.find("goes with a relative op") != std::string::npos,
                                   other = other || f.reason.find("\"base\" is \"game\"") != std::string::npos;
        CHECK(alone && other, "IR: each refusal says why");
    }
    const std::string op = R"([{"registry": "items", "select": {"id": ")" + logs + R"("}, "field": "maxStack", "op": {"mul": 4, "max": 9999, "raiseOnly": true, "base": "game"}}])";
    {
        // a generation-1 BigStacks that keeps the game's value as its base, over an old pack of 2000: 250 x 4 = 1000, as before
        const std::vector<ModInput> in = {mod("bigstacks", 1, {batch(s, "bigstacks", "alter", op)}),
                                          mod("registry-mixed-test", 0, {batch(s, "registry-mixed-test", "alter", set(2000))})};
        const Result r = compose(s, b, {}, in);
        CHECK(result(r).as_double() == 1000, "base game: x4 on the game's 250, placed above the old 2000");
        const FieldOutcome* fo = outcome(r);
        CHECK(fo && fo->chain.back().game_base.as_double() == 250, "the row keeps the game's value it computed on");
        CHECK(fo && evaluate({fo->chain.back()}, Value::integer(5000), s.registry("items")->fields.at("maxStack")).as_double() == 1000,
              "every back-end's evaluation takes the row's game value, not the value below it");
    }
    {
        // the game's value is the value below every data pack: an older boot patch's 300 is in it, an old pack's 2000 is not
        OldWrite patch;
        patch.kind = WriterKind::OldPatch, patch.mod = "oldboot", patch.who = "oldboot/stacks", patch.field = {"items", logs, "maxStack"};
        patch.op.set = true, patch.op.value = Value::integer(300);
        OldWrite pack;
        pack.kind = WriterKind::OldPack, pack.mod = "oldstacks", pack.who = "oldstacks: content/a.json", pack.field = {"items", logs, "maxStack"};
        pack.op.set = true, pack.op.value = Value::integer(2000);
        const Result r = compose(s, b, {patch, pack}, {mod("bigstacks", 1, {batch(s, "bigstacks", "alter", op)})});
        CHECK(result(r).as_double() == 1200, "base game: x4 on the older boot patch's 300 (below the packs): 1200");
    }
}

static std::string read_file(const std::string& path) {
    std::ifstream f(path, std::ios::binary);
    std::stringstream ss;
    ss << f.rdbuf();
    return ss.str();
}

// The signals of DESIGN 3.3, the same cases Kiln.Host and kiln-manage read.
static void detection_cases(const std::string& cases_path) {
    const json cases = json::parse(read_file(cases_path), nullptr, false);
    CHECK(cases.is_object() && cases.contains("cases") && cases["cases"].is_array() && !cases["cases"].empty(), "the shared cases file reads");
    if (!cases.is_object() || !cases.contains("cases")) return;
    CHECK(cases.value("switchApi", std::string()) == gate::kSwitchApi, "the switch API is the shared constant");
    int n = 0;
    for (const json& c : cases["cases"]) {
        const std::string name = c.value("name", std::string("?"));
        const int want = c.value("generation", -1);
        int got = -1;
        // a string is the file's text, read as it is (Codex R4-08: a trailing comma or a comment survives); an object is serialized
        const auto text = [](const json& v) { return v.is_string() ? v.get<std::string>() : v.dump(); };
        if (c.contains("manifest")) got = gate::manifest_generation(text(c["manifest"]));
        else if (c.contains("native")) got = gate::native_generation(text(c["native"]));
        if (got != want) std::printf("  case %s: generation %d, want %d\n", name.c_str(), got, want);
        CHECK(got == want, ("detection case: " + name).c_str());
        ++n;
    }
    std::printf("detection: %d shared cases\n", n);
    CHECK(gate::manifest_generation("not json") == 0, "an unreadable manifest is generation 0");
    // Codex R4-08: trim takes off what string.Trim (char.IsWhiteSpace) and str::trim (White_Space) take off, every such character
    // at either end and no other (U+180E, U+200B, U+FEFF and the neighbours of each range stay)
    const auto utf8 = [](uint32_t cp) {
        std::string s;
        if (cp < 0x80) s += static_cast<char>(cp);
        else if (cp < 0x800) s += static_cast<char>(0xC0 | (cp >> 6)), s += static_cast<char>(0x80 | (cp & 0x3F));
        else s += static_cast<char>(0xE0 | (cp >> 12)), s += static_cast<char>(0x80 | ((cp >> 6) & 0x3F)), s += static_cast<char>(0x80 | (cp & 0x3F));
        return s;
    };
    std::vector<uint32_t> spaces = {0x20, 0x85, 0xA0, 0x1680, 0x2028, 0x2029, 0x202F, 0x205F, 0x3000};
    for (uint32_t cp = 0x09; cp <= 0x0D; ++cp) spaces.push_back(cp);
    for (uint32_t cp = 0x2000; cp <= 0x200A; ++cp) spaces.push_back(cp);
    std::string missed;
    for (uint32_t cp : spaces)
        if (gate::trim(utf8(cp) + utf8(cp) + "0.2.33" + utf8(cp)) != "0.2.33") missed += " U+" + std::to_string(cp);
    for (uint32_t cp : {0x08u, 0x0Eu, 0x84u, 0x86u, 0x9Fu, 0xA1u, 0x167Fu, 0x1681u, 0x180Eu, 0x1FFFu, 0x200Bu, 0x2027u, 0x202Au, 0x202Eu,
                        0x2030u, 0x205Eu, 0x2060u, 0x2FFFu, 0x3001u, 0xFEFFu})
        if (gate::trim(utf8(cp) + "0.2.33" + utf8(cp)) != utf8(cp) + "0.2.33" + utf8(cp)) missed += " not U+" + std::to_string(cp);
    CHECK(missed.empty(), ("trim: Unicode whitespace as string.Trim and str::trim (decimal code points):" + missed).c_str());
    CHECK(gate::trim("\xC2\xA0") .empty() && gate::trim("") .empty() && gate::trim("a\xC2\xA0" "b") == "a\xC2\xA0" "b",
          "trim: only whitespace is nothing; whitespace inside stays");
    // Kiln.Host's order rows as the Gate's owner table takes them (kiln.internal.gate set_mod_order)
    const std::string rows = gate::gate_mod_order(R"([{"mod":"bigstacks","version":"1.5.0","gate":1},{"mod":"old","version":"1","registry":true},{"mod":"odd","gate":"1"}])");
    CHECK(rows == R"([{"gate":1,"mod":"bigstacks","state":"loaded"},{"gate":0,"mod":"old","state":"loaded"},{"gate":0,"mod":"odd","state":"loaded"}])", ("the Gate's order rows: " + rows).c_str());
    CHECK(gate::gate_mod_order("{}").empty() && gate::gate_mod_order(R"([{"version":"1"}])").empty(), "rows that are not the order hand nothing on");
}

static void bom_encoded_manifests() {
    // A JSONC manifest read from disk, including a supplementary-plane character in the name.
    namespace fs = std::filesystem;
    const auto serial = std::chrono::steady_clock::now().time_since_epoch().count();
    const auto dir = fs::temp_directory_path() / ("kiln-gate-generation-" + std::to_string(serial));
    if (!fs::create_directory(dir)) {
        CHECK(false, "the manifest fixture directory was not created");
        return;
    }
    const std::u32string input = U"{\"id\":\"bom-pack\",\"name\":\"Caf\u00e9 \U0001f43a\",\"version\":\"1.0\",\"apiVersion\":\">=0.2.33\",}";
    for (const auto& [width, little] : {std::pair{2, true}, std::pair{2, false}, std::pair{4, true}}) {
        std::string bytes;
        const auto put = [&](char32_t cp) {
            for (int n = 0; n < width; ++n) bytes.push_back(static_cast<char>(cp >> (8 * (little ? n : width - 1 - n))));
        };
        put(0xfeff);
        for (char32_t cp : input) {
            if (width == 2 && cp >= 0x10000) {
                cp -= 0x10000;
                put(0xd800 + (cp >> 10));
                put(0xdc00 + (cp & 0x3ff));
            } else put(cp);
        }
        const auto doc = gate::parse_manifest(bytes);
        CHECK(doc.is_object() && doc.value("id", "") == "bom-pack" && doc.value("name", "") == "Café 🐺",
              "BOM-encoded JSONC discovers the same id and name");
        CHECK(gate::manifest_generation(bytes) == 1, "BOM-encoded JSONC preserves the mod generation");
        {
            std::ofstream file(dir / "kiln.mod.json", std::ios::binary);
            file << bytes;
        }
        CHECK(kiln::boot::mod_id_of(dir) == "bom-pack", "the boot folder fallback discovers a BOM-encoded manifest");
    }
    fs::remove_all(dir);
}

int main(int argc, char** argv) {
    compose_partition();
    base_game();
    bom_encoded_manifests();
    detection_cases(argc > 1 ? argv[1] : "gate_generation_cases.json");
    std::printf("registry stage generation: %d checks passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
