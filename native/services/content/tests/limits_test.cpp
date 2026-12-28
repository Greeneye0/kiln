// SPDX-License-Identifier: MIT
// kiln.content registry stage: the limits registry's back-end (registry/limits.cpp) on the host: the answers, the game's values
// from its code (fake sigdb and memory), apply() over composed rows (a hook only where a value is not the game's), the hooks'
// answers over a balancing table laid out as the game's, and the lab producer's probe over fake game functions that answer
// as the hooked ones do.
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <fstream>
#include <future>
#include <cstring>
#include <map>
#include <optional>
#include <set>
#include <stdexcept>
#include <string>
#include <vector>

#include "../registry/limits.h"
#include "../registry/scene_views.h"
#include "../registry/schema_ir.h"

using namespace kc::registry;
namespace lm = kc::registry::limits;

static int checks = 0, failed = 0;
#define CHECK(c, what)                                                     \
    do {                                                                   \
        ++checks;                                                          \
        if (!(c)) {                                                        \
            ++failed;                                                      \
            std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, std::string(what).c_str()); \
        }                                                                  \
    } while (0)

namespace {

constexpr int64_t kTable = 0x1b8;
std::set<std::string> g_installed;  // the fake installer's record: the hooks "in"
bool g_hooks_fail = false;
// where the fake game's BalancingRegistry keeps its table pointer (sigdb limits/altars.registry; nullopt: not captured)
std::optional<int64_t> g_registry_slot = 0x20;

// the game's AltarLimit, then (when Kiln's hook is in) what the hook answers: as the hooked function behaves
uint32_t fake_altar(void* registry, uint32_t level) {
    uintptr_t table = 0;
    std::memcpy(&table, static_cast<uint8_t*>(registry) + g_registry_slot.value_or(0x20), sizeof table);
    if (!table) return 1;
    int32_t rel = 0;
    std::memcpy(&rel, reinterpret_cast<void*>(table + kTable), 4);
    const uint8_t v = *reinterpret_cast<const uint8_t*>(table + kTable + rel + level);
    const uint32_t original = v > 16 ? 16 : v;
    return g_installed.count("altarCap") ? lm::altar_hook_answer(registry, level, original) : original;
}
float fake_gift() {
    float f = 0;
    if (g_installed.count("giftRange") && lm::gift_hook_answer(&f)) return f;
    return 2500.0f;
}
// what reading the getter's code gives: movss xmm0,[rip+d]; ret, the literal 2500 at code + 8 + d
uint8_t g_code[16] = {0xF3, 0x0F, 0x10, 0x05, 0, 0, 0, 0, 0xC3};
float g_literal = 2500.0f;

std::map<std::string, uintptr_t> g_symbols;

lm::Env env(bool with_gift = true) {
    lm::Env e;
    e.fn_address = [with_gift](const char* n, uintptr_t* out) {
        const auto it = g_symbols.find(n);
        if (it == g_symbols.end() || (!with_gift && std::string(n) == "limits/GiftRange")) return false;
        *out = it->second;
        return true;
    };
    e.constant = [](const char* n, int64_t* out) {
        if (std::string(n) == "limits/altars.cap") return *out = 16, true;
        if (std::string(n) == "limits/altars.table") return *out = kTable, true;
        if (std::string(n) == "limits/altars.registry" && g_registry_slot) return *out = *g_registry_slot, true;
        return false;
    };
    e.read = [](uintptr_t a, void* out, size_t n) {
        if (a == reinterpret_cast<uintptr_t>(&fake_gift)) return std::memcpy(out, g_code, n), true;  // the getter's code
        std::memcpy(out, reinterpret_cast<const void*>(a), n);
        return true;
    };
    e.install = [](const std::string& name, std::string* why) {
        if (g_hooks_fail) return *why = "kiln.hooks refused the hook", false;
        g_installed.insert(name);
        return true;
    };
    e.call_altar = [](uint32_t* out, void* registry, uint32_t level) {
        *out = fake_altar(registry, level);
        return true;
    };
    e.call_gift = [with_gift](float* out) {
        if (!with_gift) return false;
        *out = fake_gift();
        return true;
    };
    return e;
}

void setup(bool with_gift = true) {
    lm::reset();
    g_registry_slot = 0x20;
    g_installed.clear();
    g_hooks_fail = false;
    g_symbols = {{"limits/AltarLimit", reinterpret_cast<uintptr_t>(&fake_altar)}, {"limits/GiftRange", reinterpret_cast<uintptr_t>(&fake_gift)}};
    // the literal lies at code + 8 + d, as the game's rip-relative read finds it: here d points from the fake's address at g_literal
    const int64_t d = static_cast<int64_t>(reinterpret_cast<intptr_t>(&g_literal) - (reinterpret_cast<intptr_t>(&fake_gift) + 8));
    const int32_t d32 = static_cast<int32_t>(d);
    if (d32 == d) std::memcpy(g_code + 4, &d32, 4);
    lm::bind(env(with_gift));
}

// a BootResource of the limits registry with one field's registry rows
map::RegistryMap g_reg;
stage::BootField field(const std::string& f, const std::string& path, Op op) {
    static Schema schema = generated_schema();
    g_reg.registry = "limits";
    g_reg.entries.kind = map::EntryKind::Hooks;
    map::Row row;
    row.field = f, row.paths = {path}, row.conv = f == "giftingRange" ? "float" : "int", row.backend = map::Backend::Hook;
    g_reg.rows[f] = row;
    ChainRow c;
    c.kind = WriterKind::Registry, c.mod = c.who = "limits-mod", c.op = op;
    return {{"limits", "game:limits", f}, &g_reg, &g_reg.rows[f], *schema.registry("limits")->field(f), {c}};
}
Op set(Value v) {
    Op o;
    o.set = true;
    o.value = std::move(v);
    return o;
}

}  // namespace

int main() {
    // The optional input is an offline copy of the sigdb instruction, never a live client.
    {
        setup();
        uint8_t instruction[] = {0x48,0xc7,0x85,0xa8,0,0,0,0,0,0,8};
        if (const auto* path = std::getenv("KILN_UI_BUDGET_SAMPLE")) {
            std::ifstream input(path, std::ios::binary);
            if (!input.read(reinterpret_cast<char*>(instruction), sizeof instruction) || input.peek() != EOF) return 1;
        }
        uint8_t original[sizeof instruction];
        std::memcpy(original, instruction, sizeof instruction);
        g_symbols["limits/UiTextureBudget"] = reinterpret_cast<uintptr_t>(instruction);
        auto e = env();
        int writes = 0;
        e.patch_budget = [&](uintptr_t at, uint32_t bytes) {
            if (at != reinterpret_cast<uintptr_t>(instruction + 7)) return false;
            ++writes;
            std::memcpy(instruction + 7, &bytes, sizeof bytes);
            return true;
        };
        lm::bind(e);
        json base;
        std::string why;
        CHECK(lm::base_value("uiTextureBytes", &base, &why) && base == 134217728, "UI heap base in bytes");
        stage::BootResource rb;
        rb.type = model::kHooksType;
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        auto apply = [&](int64_t bytes) {
            out.clear();
            rb.fields = {field("uiTextureBytes", "uiTextureBytes", set(Value::integer(bytes)))};
            return lm::apply(rb, &out, &notes);
        };
        CHECK(apply(134217728) == 1 && !writes, "unchanged budget is idle");
        instruction[0] = 0x90;
        CHECK(!apply(268435456) && !writes, "verify live instruction even after reading the base");
        instruction[0] = 0x48;
        CHECK(!apply(2147483648LL) && !writes, "a sign-extended negative size is refused");
        Op larger, smaller;
        larger.min = 268435456;
        smaller.min = 201326592;
        rb.fields = {field("uiTextureBytes", "uiTextureBytes", larger)};
        auto& rows = rb.fields.front().rows;
        auto second = rows.front();
        second.mod = second.who = "another-owner";
        second.op = smaller;
        rows.push_back(second);
        out.clear();
        CHECK(lm::apply(rb, &out, &notes) == 1 && writes == 1, "two owners request at least 256 and 192 MiB");
        uint32_t after = 0;
        std::memcpy(&after, instruction + 7, sizeof after);
        CHECK(after == 268435456 && std::memcmp(original, instruction, 7) == 0, "only the immediate changes");
        CHECK(apply(268435456) == 1 && writes == 1, "no second write to an active budget");
        CHECK(!apply(536870912) && writes == 1, "do not apply a later edit over an existing patch");
        CHECK(!lm::probe_set("uiTextureBytes", 536870912, &why), "no mid-session probe on a boot allocation");
        // Model the patch handle's release, then check the complete original again.
        const uint32_t old = static_cast<uint32_t>(base.get<int64_t>());
        std::memcpy(instruction + 7, &old, sizeof old);
        CHECK(!std::memcmp(original, instruction, sizeof original), "budget restored exactly");
        setup();
        CHECK(!lm::base_value("uiTextureBytes", &base, &why), "no budget on a server");
    }
    // ---- limits.sceneViews: settled before the stage, which only compares its own answer with it
    {
        namespace sv = scene_views;
        // A single stuck filesystem call must never stall the game's entry or publish a late answer.
        std::promise<void> resume, done;
        auto finished = done.get_future();
        bool expired = false;
        try {
            sv::before_start([wait = resume.get_future(), finish = std::move(done)]() mutable {
                wait.wait();
                finish.set_value();
                return 1;
            }, std::chrono::milliseconds(10));
        } catch (const std::runtime_error&) {
            expired = true;
        }
        resume.set_value();
        finished.get();
        CHECK(expired && sv::before_start([] { return 2; }) == 2, "a stalled scan is abandoned and cannot replace the answer");
        json base;
        std::string why;
        setup();
        CHECK(!lm::base_value("sceneViews", &base, &why) && why.find("server") != std::string::npos, "no second view on a server: " + why);
        lm::Env e = env();
        e.draws = [] { return true; };
        lm::bind(e);
        CHECK(lm::base_value("sceneViews", &base, &why) && base == 0, "the game's own is none");
        auto apply = [&](int64_t views, std::string* refused) {
            stage::BootResource rb;
            rb.type = model::kHooksType;
            rb.fields = {field("sceneViews", "sceneViews", set(Value::integer(views)))};
            std::vector<stage::BootOutcome> out;
            std::vector<std::string> notes;
            const size_t n = lm::apply(rb, &out, &notes);
            *refused = out.empty() ? "" : out.front().why;
            return n;
        };
        sv::reset();
        CHECK(!sv::read().settled && !sv::read().start, "nothing before the game's entry");
        std::string refused;
        CHECK(!apply(1, &refused) && refused.find("nothing asked") != std::string::npos, "the stage alone makes no room: " + refused);
        sv::reset();
        int asked = 0;
        const sv::Compose one = [&](int64_t* out, std::vector<std::string>* mods) { return ++asked, *out = 1, *mods = {"portals", "mirrors"}, true; };
        CHECK(sv::settle(one).start == 1 && sv::settle(one).mods == "portals, mirrors" && asked == 1, "settled once, with who asked");
        CHECK(apply(1, &refused) == 1 && refused.empty() && sv::read().now == 1, "the same number is what this start was made with");
        CHECK(!apply(2, &refused) && refused.find("took 1") != std::string::npos && refused.find("content file") != std::string::npos,
              "code that asks for another number is too late, and is told where to put it: " + refused);
        CHECK(sv::read().start == 1 && sv::read().now == 2, "the next start would take it");
        CHECK(!lm::probe_set("sceneViews", 2, &why) && lm::answering().empty() && g_installed.empty(), "no probe, no hook of its own");
        sv::reset();
        CHECK(!sv::settle([](int64_t*, std::vector<std::string>*) { return false; }).start && sv::read().settled, "nobody asked: none, and that is final");
        CHECK(!apply(1, &refused) && sv::settle(one).start == 0 && asked == 1, "a later request does not change this start");
        sv::reset();
        CHECK(!sv::settle([](int64_t* out, std::vector<std::string>*) { return *out = -5, true; }).start, "a negative number is none");
        sv::reset();
        setup();
    }
    // ---- room for a world's animated bodies: both values go to kiln.bodies, the game's own asks for nothing
    for (const bool client : {false, true}) {
        setup();
        const int64_t stock = client ? 26214400 : 46137344;
        std::vector<std::pair<uint64_t, uint32_t>> asked;
        std::string off;
        bool measured = true;
        auto e = env();
        e.client = client;
        e.feature = [&](const char* n) {
            return measured && (std::string(n) == "qualified/build.body_store_dynamic" ||
                                (client && std::string(n) == "qualified/build.body_store_display"));
        };
        e.constant = [](const char* n, int64_t* out) {
            const std::string s = n;
            if (s == "build/bodies.count") return *out = 2048, true;
            if (s == "build/bodies.server_heap") return *out = 46137344, true;
            if (s == "build/bodies.client_heap") return *out = 26214400, true;
            return false;
        };
        e.ask_bodies = [&](uint64_t bytes, uint32_t places, std::string* why) {
            asked.push_back({bytes, places});
            return *why = off, off.empty();
        };
        lm::bind(e);
        json base;
        std::string why;
        CHECK(lm::base_value("animatedBodyMemory", &base, &why) && base == stock, "bodies: the base is this process's store: " + why);
        CHECK(lm::base_value("animatedBodies", &base, &why) && base == 2048, "bodies: the game's places: " + why);
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        auto apply = [&](std::vector<std::pair<std::string, int64_t>> values) {
            out.clear();
            stage::BootResource rb;
            rb.type = model::kHooksType;
            for (const auto& [n, v] : values) rb.fields.push_back(field(n, n, set(Value::integer(v))));
            return lm::apply(rb, &out, &notes);
        };
        CHECK(apply({{"animatedBodyMemory", stock}, {"animatedBodies", 2048}}) == 2 && asked.empty(), "bodies: the game's own values ask for nothing");
        CHECK(apply({{"animatedBodyMemory", 26214400}}) == 1 && asked.empty(), "bodies: nor does one that is not more than this store has");
        CHECK(apply({{"animatedBodyMemory", 134217728}}) == 1 && asked.size() == 1 && asked.back() == (std::pair<uint64_t, uint32_t>{134217728, 0}),
              "bodies: more memory is asked for");
        CHECK(apply({{"animatedBodies", 4096}}) == 1 && asked.size() == 2 && asked.back() == (std::pair<uint64_t, uint32_t>{134217728, 4096}),
              "bodies: more places too, with the memory asked for before");
        CHECK(lm::answering().empty() && !lm::probe_set("animatedBodies", 4096, &why), "bodies: no hook of kiln.content's own, no probe");
        CHECK(apply({{"animatedBodies", 2048}}) == 1 && asked.back() == (std::pair<uint64_t, uint32_t>{134217728, 0}),
              "bodies: reverting places withdraws only that request");
        CHECK(apply({{"animatedBodyMemory", stock}}) == 1 && asked.back() == (std::pair<uint64_t, uint32_t>{0, 0}),
              "bodies: reverting the last request lets the next world keep its own heap");
        off = "it is off in kiln/config/build.json (bodyStoreDynamic)";
        CHECK(apply({{"animatedBodies", 8192}}) == 0 && !out.front().ok && out.front().why.find("bodyStoreDynamic") != std::string::npos,
              "bodies: kiln.build's reason is the outcome's");
        setup();
        measured = false;
        lm::bind(e);
        asked.clear();
        CHECK(!lm::base_value("animatedBodies", &base, &why) && asked.empty(), "bodies: a base read never requests a hook");
        off = why;
        CHECK(apply({{"animatedBodies", 4096}}) == 0 && asked.size() == 1 && out.front().why == why,
              "bodies: even an unresolved base must notify kiln.bodies for OffReason");
        std::vector<Refusal> refused(1);
        refused[0].registry = "limits";
        refused[0].field = "animatedBodyMemory";
        refused[0].reason = "unmapped";
        lm::explain_body_refusals(refused);
        CHECK(asked.size() == 2 && refused[0].reason.find(why) != std::string::npos,
              "bodies: even when refused before boot, an unsupported build reports why");
    }
    // ---- the answers
    CHECK(lm::altar_answer(16, 16, 0, std::nullopt) == 16, "no cap: the game's own answer");
    CHECK(lm::altar_answer(16, 16, 10, std::nullopt) == 10 && lm::altar_answer(7, 16, 10, std::nullopt) == 7, "a lower cap: min(the game's, cap)");
    CHECK(lm::altar_answer(16, 16, 20, 255u) == 20 && lm::altar_answer(16, 16, 20, 18u) == 18 && lm::altar_answer(5, 16, 20, 5u) == 5,
          "above the game's 16: min(the level's value, cap)");
    CHECK(lm::altar_answer(16, 16, 20, std::nullopt) == 16, "above 16 with an unreadable table: the game's own answer, never a guess");
    CHECK(lm::gift_answer(50) == 2500.0f && lm::gift_answer(1000) == 1e6f, "the gift getter answers the squared distance");
    CHECK(lm::gift_range_of(2500.0f) == 50.0 && !lm::gift_range_of(0) && !lm::gift_range_of(-4) && !lm::gift_range_of(NAN), "the game's range in metres");
    CHECK(lm::known("altarCap") && lm::known("giftRange") && !lm::known("maxAltars"), "the hook values by their rows' names");

    // ---- the game's values from its code
    setup();
    json v;
    std::string why;
    CHECK(lm::base_value("altarCap", &v, &why) && v == 16, "altarCap: the game's 16 (limits/altars.cap): " + why);
    CHECK(lm::base_value("giftRange", &v, &why) && v.get<double>() == 50.0, "giftRange: the getter's literal 2500 is 50 m: " + why);
    CHECK(!lm::base_value("noSuch", &v, &why) && why.find("no hook value") != std::string::npos, "an unknown value: " + why);
    setup();  // the shape is checked at the first read (later reads keep the first: P71)
    g_code[0] = 0x90;
    CHECK(!lm::base_value("giftRange", &v, &why) && why.find("another shape") != std::string::npos, "a getter of another shape is refused: " + why);
    g_code[0] = 0xF3;

    // ---- apply: composed over the game's values; a hook only where a value is not the game's
    {
        stage::BootResource rb;
        rb.type = model::kHooksType;
        rb.fields = {field("maxAltars", "altarCap", set(Value::integer(20))), field("giftingRange", "giftRange", [] { Op o; o.mul = 4; return o; }())};
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        const size_t n = lm::apply(rb, &out, &notes);
        CHECK(n == 2 && out.size() == 2 && out[0].ok && out[1].ok && out[0].written == Value::integer(20) && out[1].written == Value::number(200),
              "both taken: 20 altars, 50 m x4 = 200 m");
        CHECK(g_installed == std::set<std::string>({"altarCap", "giftRange"}), "both hooks in");
        const lm::Answers a = lm::answers();
        CHECK(a.altar_cap == 20 && a.game_altar_cap == 16 && a.altar_table == kTable && a.altar_registry == 0x20 && a.gift_squared == 40000.0f,
              "the answers the hooks give");
        CHECK(notes.size() == 2 && notes[0].find("limits.maxAltars = 20 (Kiln's hook answers the game's check with it; the game's own is 16)") != std::string::npos,
              "kiln.log: " + (notes.empty() ? std::string() : notes[0]));
        const json st = lm::state();
        CHECK(st["altarCap"]["hooked"] == true && st["altarCap"]["value"] == 20 && st["giftRange"]["game"] == 50, "state: " + st.dump());
        // the hooks over a balancing table as the game lays it out: registry +0x20 -> table, table +0x1b8 -> {rel, count} -> levels
        std::vector<uint8_t> table(kTable + 8 + 3, 0);
        const int32_t rel = 8;
        const uint32_t count = 3;
        std::memcpy(table.data() + kTable, &rel, 4), std::memcpy(table.data() + kTable + 4, &count, 4);
        table[kTable + 8] = 5, table[kTable + 9] = 17, table[kTable + 10] = 30;
        uint8_t registry[0x40] = {};
        const uintptr_t t = reinterpret_cast<uintptr_t>(table.data());
        std::memcpy(registry + 0x20, &t, sizeof t);
        CHECK(lm::altar_hook_answer(registry, 2, 16) == 20 && lm::altar_hook_answer(registry, 1, 16) == 17 && lm::altar_hook_answer(registry, 0, 5) == 5,
              "cap 20: min(the level's value, 20) at each level");
        CHECK(lm::altar_hook_answer(registry, 7, 16) == 16, "a level past the table: the game's own answer");
        CHECK(fake_altar(registry, 2) == 20, "the hooked function answers 20 where the game says 16");
        float sq = 0;
        CHECK(lm::gift_hook_answer(&sq) && sq == 40000.0f && fake_gift() == 40000.0f, "the gift getter answers 200 m squared");
    }
    // the game's own values: nothing hooked, the game answers
    {
        setup();
        stage::BootResource rb;
        rb.type = model::kHooksType;
        rb.fields = {field("maxAltars", "altarCap", set(Value::integer(16)))};
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        CHECK(lm::apply(rb, &out, &notes) == 1 && out[0].ok && g_installed.empty() && lm::answers().altar_cap == 0,
              "16 is the game's own: taken, no hook");
        CHECK(!notes.empty() && notes[0].find("(the game's own: no hook)") != std::string::npos, "kiln.log says so");
    }
    // the lab's first proof: the producer's probe put Kiln's hook in before the stage read the game's value, and the getter's
    // first bytes were the hook's jump: the game's values are read once, before any hook, and kept
    {
        setup();
        CHECK(lm::base_value("giftRange", &v, &why) && v.get<double>() == 50.0, "read before the hook: " + why);
        CHECK(lm::probe_set("giftRange", 62.5, &why), "the producer's probe: the hook goes in: " + why);
        lm::probe_clear("giftRange");
        g_code[0] = 0xE9;  // the hook's jump over the getter's first instruction
        CHECK(lm::base_value("giftRange", &v, &why) && v.get<double>() == 50.0, "after the hook went in: still the game's 50 m: " + why);
        stage::BootResource rb;
        rb.type = model::kHooksType;
        rb.fields = {field("giftingRange", "giftRange", set(Value::number(500)))};
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        CHECK(lm::apply(rb, &out, &notes) == 1 && out[0].ok && fake_gift() == 250000.0f, "the stage's value is taken: 500 m: " + (out.empty() ? std::string() : out[0].why));
        g_code[0] = 0xF3;
    }
    // dev.32 review: another module hooked the getter before Kiln first read it (a plugin, a mod's early hook; or a lazy first
    // decode after a mod's OnLoad hook): the live bytes begin with its jump, but the game's value comes from the exe file's code
    // (kiln.hooks read_original), so Kiln still knows the game's 50 m and takes the stage's value
    {
        setup();
        lm::Env e = env();
        e.read_code = [](uintptr_t a, void* out, size_t n) {  // the exe file's bytes: the getter as the game shipped it
            if (a != reinterpret_cast<uintptr_t>(&fake_gift)) return false;
            uint8_t shipped[16] = {0xF3, 0x0F, 0x10, 0x05, 0, 0, 0, 0, 0xC3};
            std::memcpy(shipped + 4, g_code + 4, 4);
            return std::memcpy(out, shipped, n), true;
        };
        lm::bind(e);
        g_code[0] = 0xE9;  // the live bytes: another module's jump over the getter's first instruction
        CHECK(lm::base_value("giftRange", &v, &why) && v.get<double>() == 50.0, "hooked before Kiln read it: the game's 50 m from the exe's code: " + why);
        g_code[0] = 0xF3;
        setup();
        lm::Env f = env();
        f.read_code = [](uintptr_t, void*, size_t) { return false; };  // no exe file view: the live bytes, as before
        lm::bind(f);
        CHECK(lm::base_value("giftRange", &v, &why) && v.get<double>() == 50.0, "without the exe's code: the live bytes: " + why);
    }
    // a range of 0 m is a value (no gift at any distance), not "the game's own"
    {
        setup();
        stage::BootResource rb;
        rb.type = model::kHooksType;
        rb.fields = {field("giftingRange", "giftRange", set(Value::number(0)))};
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        float sq = -1;
        CHECK(lm::apply(rb, &out, &notes) == 1 && out[0].ok && lm::answers().gift_answers && lm::gift_hook_answer(&sq) && sq == 0.0f && fake_gift() == 0.0f,
              "giftingRange 0: the getter answers 0, not the game's 2500");
    }
    // a build without the getter, and hooks that cannot go in: refused per field, with why
    {
        setup(false);
        stage::BootResource rb;
        rb.type = model::kHooksType;
        rb.fields = {field("giftingRange", "giftRange", set(Value::number(100))), field("maxAltars", "altarCap", set(Value::integer(30)))};
        g_hooks_fail = true;
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        CHECK(lm::apply(rb, &out, &notes) == 0 && out.size() == 2 && !out[0].ok && out[0].why.find("was not found on this game build") != std::string::npos,
              "no getter on this build: refused: " + (out.empty() ? std::string() : out[0].why));
        CHECK(out.size() == 2 && !out[1].ok && out[1].why.find("could not go in") != std::string::npos && lm::answers().altar_cap == 0,
              "the hook refused: not taken, the game's own stays: " + (out.size() < 2 ? std::string() : out[1].why));
    }
    // ---- the lab producer: a probe for a moment, the game's function called over a scratch table
    {
        setup();
        CHECK(lm::game_answer("altarCap", 255, &why) == 16.0 && lm::game_answer("giftRange", 0, &why) == 50.0, "before: the game's 16 and 50 m: " + why);
        CHECK(lm::probe_set("altarCap", 17, &why) && lm::probe_set("giftRange", 62.5, &why), "probes set: " + why);
        CHECK(lm::game_answer("altarCap", 255, &why) == 17.0 && lm::game_answer("giftRange", 0, &why) == 62.5, "the hooked functions answer the probes");
        lm::probe_clear("altarCap"), lm::probe_clear("giftRange");
        CHECK(lm::game_answer("altarCap", 255, &why) == 16.0 && lm::game_answer("giftRange", 0, &why) == 50.0, "taken back: the game's own again");
    }
    // ---- where the registry keeps its table pointer comes from the build (limits/altars.registry, 0.2.0-dev.32.16): Kiln's
    // scratch registry and its hook's read follow the captured slot, and a build without it holds altarCap with a reason
    {
        CHECK(lm::registry_slot_ok(0x20) && lm::registry_slot_ok(8) && lm::registry_slot_ok(0x78) && !lm::registry_slot_ok(0) &&
                  !lm::registry_slot_ok(-8) && !lm::registry_slot_ok(0x21) && !lm::registry_slot_ok(0x80),
              "a slot is a positive, pointer-aligned one-byte displacement");
        setup();
        g_registry_slot = 0x28;  // a build whose registry moved the table pointer: the game's own function reads +0x28
        CHECK(lm::game_answer("altarCap", 255, &why) == 16.0, "the scratch registry puts the table at the captured slot: " + why);
        stage::BootResource rb;
        rb.type = model::kHooksType;
        rb.fields = {field("maxAltars", "altarCap", set(Value::integer(20)))};
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        CHECK(lm::apply(rb, &out, &notes) == 1 && lm::answers().altar_registry == 0x28, "taken over the slot of this build");
        std::vector<uint8_t> table(kTable + 8 + 3, 0);
        const int32_t rel = 8;
        const uint32_t count = 3;
        std::memcpy(table.data() + kTable, &rel, 4), std::memcpy(table.data() + kTable + 4, &count, 4);
        table[kTable + 10] = 30;
        uint8_t registry[0x40] = {};
        const uintptr_t t = reinterpret_cast<uintptr_t>(table.data());
        std::memcpy(registry + 0x28, &t, sizeof t);
        CHECK(lm::altar_hook_answer(registry, 2, 16) == 20 && fake_altar(registry, 2) == 20, "the hook reads the level's value at +0x28 too");
        for (std::optional<int64_t> bad : {std::optional<int64_t>{}, std::optional<int64_t>{0x21}, std::optional<int64_t>{0x80}}) {
            setup();
            g_registry_slot = bad;
            const bool refused = !lm::base_value("altarCap", &v, &why) && why.find("another shape") != std::string::npos;
            CHECK(refused && !lm::game_answer("altarCap", 255, &why) && why.find("another shape") != std::string::npos,
                  "no usable limits/altars.registry: the game's altar value is not read, Kiln's scratch call is refused: " + why);
            CHECK(lm::base_value("giftRange", &v, &why) && v.get<double>() == 50.0, "the gifting range does not need it: " + why);
        }
        setup();
        g_registry_slot.reset();
        CHECK(!lm::table_value_at(registry, 2), "the hook never reads the table before the slot was read");
    }
    // ---- another hook of the same game function (dev.32 review): More Flame Altars' own AltarLimitHook is a link of the chain
    // kiln.hooks keeps on the altar check; the first link that answers by itself decides. Warned and reported, never refused.
    {
        const json map = json::parse(R"({"format": 1, "targets": [
            {"rva": "0x93de70", "links": [{"owner": "service:kiln-content.dll", "kind": "raw", "label": "limits/GiftRange"}], "foreignBefore": null, "foreignOver": null},
            {"rva": "0x93dea0", "links": [
                {"owner": "service:kiln-content.dll", "kind": "raw", "priority": 0, "label": "limits/AltarLimit"},
                {"owner": "mod:more-flame-altars", "kind": "structured", "priority": 0, "label": "more-flame-altars/AltarLimit"}],
             "foreignBefore": null, "foreignOver": null},
            {"rva": "0x111111", "links": [{"owner": "mod:more-flame-altars", "kind": "raw"}], "foreignBefore": null, "foreignOver": null},
            {"rva": "0x222222", "links": [{"owner": "mod:early", "kind": "raw"}, {"owner": "service:kiln-content.dll", "kind": "raw"}],
             "foreignBefore": {"module": "enshwick.dll", "offset": "0x10"}, "foreignOver": {"module": "xhl.dll", "offset": "0x20"}}]})");
        auto others = lm::other_hooks(map, 0x93dea0, "kiln-content");
        CHECK(others.size() == 1 && others[0].owner == "mod:more-flame-altars" && !others[0].before && !others[0].foreign,
              "the altar check: More Flame Altars' link after Kiln's (Kiln hooked at the stage, the mod in its OnLoad)");
        CHECK(lm::other_hooks(map, 0x93de70, "kiln-content").empty(), "the gift getter: Kiln's link alone");
        CHECK(lm::other_hooks(map, 0x111111, "kiln-content").empty(), "a function without Kiln's link: nothing of Kiln's is in conflict");
        CHECK(lm::other_hooks(map, 0x333333, "kiln-content").empty() && lm::other_hooks(json::array(), 0x93dea0, "kiln-content").empty(),
              "no such target, or not a hook map: nothing");
        const auto order = lm::other_hooks(map, 0x222222, "kiln-content");
        CHECK(order.size() == 3 && order[0].owner == "xhl.dll" && order[0].before && order[0].foreign && order[1].owner == "mod:early" &&
                  order[1].before && !order[1].foreign && order[2].owner == "enshwick.dll" && !order[2].before && order[2].foreign,
              "chain order: a jump over Kiln's detour first, a link before Kiln's, a jump Kiln's detour sits in front of last");

        // Kiln runs first above the game's 16: its answer is min(the level's table value, the cap), the other hook's is unused
        auto lines = lm::hook_lines("altarCap", others, 20, 16, "big-bases");
        CHECK(lines.size() == 1 && lines[0].field.text() == "limits[game:limits].maxAltars" && lines[0].kind == LineKind::Overridden &&
                  lines[0].winner == "big-bases" && lines[0].loser == "more-flame-altars" && lines[0].certainty == Certainty::Certain,
              "one certain line: the registry's mod over More Flame Altars");
        CHECK(!lines.empty() && lines[0].text.find("more-flame-altars hooks the game's altar check too, an older path, while Kiln's hook answers it with "
                                                   "limits.maxAltars 20 (big-bases); Kiln's hook runs first and answers by itself, so more-flame-altars's own "
                                                   "answer is not used") != std::string::npos,
              "the text: " + (lines.empty() ? std::string() : lines[0].text));
        CHECK(!lines.empty() && lines[0].text.find("AltarLimit") == std::string::npos && lines[0].text.find("0x") == std::string::npos,
              "Kiln words: no symbol, no address");
        // a lower cap: Kiln's hook caps the answer of the rest of the chain
        lines = lm::hook_lines("altarCap", others, 10, 16, "few-altars");
        CHECK(lines.size() == 1 && lines[0].kind == LineKind::ComposedOn && lines[0].winner == "few-altars" &&
                  lines[0].text.find("caps more-flame-altars's answer at 10") != std::string::npos,
              "a lower cap composes on the other hook's answer: " + (lines.empty() ? std::string() : lines[0].text));
        // the other hook first (hooked before the stage): it answers by itself
        lines = lm::hook_lines("giftRange", {{"mod:early", true, false}}, 500, 50, "far-gifts");
        CHECK(lines.size() == 1 && lines[0].kind == LineKind::Overridden && lines[0].winner == "early" && lines[0].loser == "far-gifts" &&
                  lines[0].field.field == "giftingRange" &&
                  lines[0].text.find("early's hook runs first, so limits.giftingRange applies only where it calls on to the game's own answer") != std::string::npos,
              "another hook first wins: " + (lines.empty() ? std::string() : lines[0].text));
        // another module's jump: best effort
        lines = lm::hook_lines("altarCap", {{"xhl.dll", true, true}}, 20, 16, "big-bases");
        CHECK(lines.size() == 1 && lines[0].certainty == Certainty::BestEffort && lines[0].text.find("xhl.dll changed the game's altar check outside Kiln's hooks (best effort)") != std::string::npos,
              "a foreign jump is a best-effort line: " + (lines.empty() ? std::string() : lines[0].text));
        CHECK(lm::hook_lines("altarCap", {}, 20, 16, "big-bases").empty(), "no other hook: no line");

        // what answers now: a value taken that is not the game's, its hook in
        setup();
        stage::BootResource rb;
        rb.type = model::kHooksType;
        rb.fields = {field("maxAltars", "altarCap", set(Value::integer(20))), field("giftingRange", "giftRange", set(Value::number(50)))};
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        lm::apply(rb, &out, &notes);
        const auto now = lm::answering();
        CHECK(now.size() == 1 && now.count("altarCap") && now.at("altarCap") == std::make_pair(20.0, 16.0),
              "answering: the altar cap 20 over the game's 16; the gifting range is the game's 50 (no hook)");
        CHECK(lm::field_of_value("altarCap") == "maxAltars" && lm::field_of_value("giftRange") == "giftingRange", "the fields of the values");
        setup();
        lm::probe_set("altarCap", 17, &why);
        CHECK(lm::answering().empty(), "a lab probe is no registry value: nothing answers for the registry");
        lm::probe_clear("altarCap");
    }
    // ---- dev.32 api-shape: the altar rule's two values. A table above the cap in effect is said, with what to raise ----
    {
        auto table = [](std::vector<int64_t> v) {
            stage::BootOutcome o;
            o.field = {"balance", "game:balance", "altarsPerFlameLevel"}, o.ok = true;
            std::vector<Value> l;
            for (int64_t x : v) l.push_back(Value::integer(x));
            o.written = Value::of_list(std::move(l));
            return o;
        };
        auto cap = [](int64_t v, bool ok = true) {
            stage::BootOutcome o;
            o.field = {"limits", "game:limits", "maxAltars"}, o.ok = ok, o.written = Value::integer(v);
            return o;
        };
        const auto raised = lm::altar_notes({table({1, 2, 4, 20, 20})}, 16);
        CHECK(raised.size() == 1 && raised[0].find("up to 20 Flame Altars (from Flame level 3)") != std::string::npos &&
                  raised[0].find("limits.maxAltars 16, the game's own") != std::string::npos && raised[0].find("raise limits.maxAltars too") != std::string::npos,
              "a table above the game's 16 without the cap raised is said: " + (raised.empty() ? std::string("(none)") : raised[0]));
        // KR-TC92: a mod that answers the altar check itself (More Flame Altars' limits/AltarLimit hook) hooks after this
        // note; it must not claim flatly that those levels allow 16
        CHECK(raised.size() == 1 && raised[0].find("Unless a mod answers that check itself (a hook on limits/AltarLimit") != std::string::npos &&
                  raised[0].find("): those levels allow") == std::string::npos,
              "the note leaves room for a mod's own altar check: " + (raised.empty() ? std::string("(none)") : raised[0]));
        CHECK(lm::altar_notes({table({1, 2, 4, 20, 20}), cap(20)}, 16).empty(), "both raised: nothing to say");
        CHECK(lm::altar_notes({table({1, 2, 4, 16, 16})}, 16).empty(), "a table at the game's 16: nothing to say");
        const auto lowered = lm::altar_notes({table({1, 2, 8}), cap(4)}, 16);
        CHECK(lowered.size() == 1 && lowered[0].find("above the 4 the game's altar check allows") != std::string::npos &&
                  lowered[0].find("the game's own") == std::string::npos,
              "a cap a mod lowered below the table is said too (the levels above it allow the cap)");
        CHECK(lm::altar_notes({table({1, 2, 20}), cap(30, false)}, 16).size() == 1, "a cap that was not taken is the game's 16");
        CHECK(lm::altar_notes({cap(20)}, 16).empty() && lm::altar_notes({table({1, 20})}, 0).empty(), "no table written, or no cap known: nothing");
    }

    std::printf("limits-test: %d checks, %d failed\n", checks, failed);
    return failed ? 1 : 0;
}
