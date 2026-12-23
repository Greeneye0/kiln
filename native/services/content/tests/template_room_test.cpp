// SPDX-License-Identifier: MIT
// kiln.content: how many creature templates are left (template_room.h), on the host. Made-up world storages with the
// game's layout (a registry holding the TemplateInfo count and capacity and the GUID -> TemplateInfo map), made-up mods
// and loaders: what is read, who each template is counted to, the lines kiln.log gets and when, the warning, the
// refusal's words, and the remembered count of the game's own.
#include "../template_room.h"

#include <cstdio>
#include <cstring>

namespace room = kc::gd::room;

namespace {

int g_failed = 0;
void check(bool ok, const std::string& what) {
    if (!ok) std::printf("FAIL %s\n", what.c_str()), ++g_failed;
}
void equal(const std::string& got, const std::string& want, const std::string& what) {
    if (got != want) std::printf("FAIL %s\n  got:  %s\n  want: %s\n", what.c_str(), got.c_str(), want.c_str()), ++g_failed;
}

room::Guid guid(uint32_t n) {
    room::Guid g{};
    std::memcpy(g.data(), &n, sizeof n);
    g[15] = 0x5a;
    return g;
}
uint32_t number(const room::Guid& g) {
    uint32_t n = 0;
    std::memcpy(&n, g.data(), sizeof n);
    return n;
}

// ---- a made-up world ----
constexpr room::Layout kLayout{/*storage*/ 0x40, /*array*/ 0x280, /*count*/ 8, /*cap*/ 0x10, /*map*/ 0x400, /*map_cap*/ 0x10,
                               /*map_bits*/ 8, /*map_keys*/ 0x28};
struct World {
    std::vector<uint8_t> world = std::vector<uint8_t>(0x100), registry = std::vector<uint8_t>(0x500), keys;
    std::vector<uint64_t> bits;
    uint64_t map_cap = 1;
    World(uint32_t templates, uint64_t cap, uint32_t first = 1) {
        while (map_cap < templates * 2ull) map_cap *= 2;
        keys.resize(map_cap * 16);
        bits.resize((map_cap + 63) / 64);
        for (uint32_t i = 0; i < templates; ++i) {
            const uint64_t slot = (i * 2ull + 1) % map_cap;  // gaps between the occupied slots
            const room::Guid g = guid(first + i);
            std::memcpy(&keys[slot * 16], g.data(), 16);
            bits[slot >> 6] |= 1ull << (slot & 63);
        }
        put(world, kLayout.storage, reinterpret_cast<uintptr_t>(registry.data()));
        put(registry, kLayout.tmpl_array + kLayout.count, uint64_t{templates});
        put(registry, kLayout.tmpl_array + kLayout.cap, cap);
        put(registry, kLayout.map + kLayout.map_cap, map_cap);
        put(registry, kLayout.map + kLayout.map_bits, reinterpret_cast<uintptr_t>(bits.data()));
        put(registry, kLayout.map + kLayout.map_keys, reinterpret_cast<uintptr_t>(keys.data()));
    }
    template <class T>
    static void put(std::vector<uint8_t>& b, int64_t at, T v) {
        std::memcpy(&b[static_cast<size_t>(at)], &v, sizeof v);
    }
    uintptr_t address() const { return reinterpret_cast<uintptr_t>(world.data()); }
};
const room::Reader kRead = [](uintptr_t at, void* out, size_t n) {
    if (!at) return false;
    std::memcpy(out, reinterpret_cast<const void*>(at), n);
    return true;
};

room::Table table(uint32_t templates, uint64_t cap) {
    World w(templates, cap);
    room::Table t;
    check(room::read_table(kRead, w.address(), kLayout, &t), "a world's table is read");
    return t;
}

// Templates [from, from + n) belong to `who`.
struct Owner {
    uint32_t from, n;
    const char* who;
    bool loader = false;
};
room::Classify owners(std::vector<Owner> list) {
    return [list](const room::Guid& g) -> std::optional<room::Added> {
        for (const Owner& o : list)
            if (number(g) >= o.from && number(g) < o.from + o.n) return room::Added{o.who, o.loader};
        return std::nullopt;
    };
}

void reading() {
    const room::Table t = table(12766, 13000);
    check(t.cap == 13000 && t.guids.size() == 12766, "capacity and every template, from the table itself");
    check(table(20, 64).cap == 64, "another size of table is read as it is (no size is assumed)");
    {
        World w(10, 13000);
        World::put(w.registry, kLayout.tmpl_array + kLayout.count, uint64_t{11});
        room::Table x;
        check(!room::read_table(kRead, w.address(), kLayout, &x), "a map that does not hold the table's count is not trusted");
    }
    {
        World w(10, 13000);
        World::put(w.registry, kLayout.tmpl_array + kLayout.cap, uint64_t{9});
        room::Table x;
        check(!room::read_table(kRead, w.address(), kLayout, &x), "more templates than places: not a table");
    }
    {
        World w(10, 13000);
        World::put(w.registry, kLayout.map + kLayout.map_cap, uint64_t{24});
        room::Table x;
        check(!room::read_table(kRead, w.address(), kLayout, &x), "a map capacity that is no power of two");
    }
    {
        World w(10, 13000);
        World::put(w.world, kLayout.storage, uintptr_t{0});
        room::Table x;
        check(!room::read_table(kRead, w.address(), kLayout, &x), "no storage: nothing is read");
        room::Layout off = kLayout;
        off.map = -1;
        check(!room::read_table(kRead, w.address(), off, &x), "an offset this build did not verify: nothing is read");
    }
}

// The owner's example: 12,454 of the game's own, 13,000 places, War Horse 190, More Spells 80, four others 42.
std::vector<Owner> example() {
    return {{12455, 190, "War Horse"}, {12645, 80, "More Spells"}, {12725, 20, "Bears"}, {12745, 12, "Ants"}, {12757, 6, "Crows"}, {12763, 4, "Doors"}};
}

void counting() {
    const room::Table t = table(12454 + 312, 13000);
    const room::Room r = room::tally(t, owners(example()), true, std::nullopt);
    check(r.game && *r.game == 12454 && r.added() == 312 && r.left() == 234, "the game's own is what nobody added");
    equal(room::line(r), "templates: mods use 312 of the 546 the game leaves free (War Horse 190, More Spells 80, 4 others 42); 234 left",
          "the line");
    // the same templates listed by the mods in another order give the same line
    std::vector<Owner> back = example();
    std::reverse(back.begin(), back.end());
    equal(room::line(room::tally(t, owners(back), true, std::nullopt)), room::line(r), "load order does not change the line");
    // two claims of one template count it once (the first answer is taken)
    std::vector<Owner> twice = example();
    twice.push_back({12455, 190, "Copy Cat"});
    check(room::tally(t, owners(twice), true, std::nullopt).added() == 312, "no template counts twice");
    // three or fewer contributors are all named
    equal(room::line(room::tally(table(12454 + 6, 13000), owners({{12455, 1, "B"}, {12456, 3, "C"}, {12459, 2, "A"}}), true, std::nullopt)),
          "templates: mods use 6 of the 546 the game leaves free (C 3, A 2, B 1); 540 left", "three are all named, largest first");
    equal(room::line(room::tally(table(12454, 13000), owners({}), true, std::nullopt)),
          "templates: mods use 0 of the 546 the game leaves free; 546 left", "no mod adds any");
    // what a loader added without a name is one entry
    const room::Room l = room::tally(table(12454 + 50, 13000), owners({{12455, 40, "other loaders", true}, {12495, 10, "eml:bears", true}}),
                                     true, std::nullopt);
    equal(room::line(l), "templates: mods use 50 of the 546 the game leaves free (other loaders 40, eml:bears 10); 496 left",
          "what loaders added");
    check(l.loaders() == 50, "the loaders' share is told apart from Kiln's mods'");
}

// Another loader changed the game's data and kept no record.
void unrecorded() {
    const room::Table t = table(12454 + 200 + 58, 13000);
    const std::vector<Owner> kiln{{12455 + 58, 150, "War Horse"}, {12455 + 58 + 150, 50, "More Spells"}};
    const room::Room unknown = room::tally(t, owners(kiln), false, std::nullopt);
    check(!unknown.game, "the game's own is not known then");
    equal(room::line(unknown),
          "templates: 12712 of 13000 places used, 288 left; mods through Kiln use 200 (War Horse 150, More Spells 50). Another loader "
          "changed the game's data and kept no record, so what it added cannot be told apart from the game's own",
          "nothing that is not measured");
    equal(room::line(room::tally(table(100, 13000), owners({}), false, std::nullopt)),
          "templates: 100 of 13000 places used, 12900 left; no mod through Kiln adds any. Another loader changed the game's data and "
          "kept no record, so what it added cannot be told apart from the game's own",
          "no Kiln mod either");
    const room::Room remembered = room::tally(t, owners(kiln), false, 12454);
    check(remembered.game && *remembered.game == 12454, "the count an earlier clean start of this build measured");
    equal(room::line(remembered),
          "templates: mods use 258 of the 546 the game leaves free (War Horse 150, other loaders 58, More Spells 50); 288 left",
          "the rest is the other loader's");
    check(remembered.loaders() == 58, "... and counted as a loader's");
    const room::Room fewer = room::tally(table(12400, 13000), owners({}), false, 12454);
    check(!fewer.game, "fewer templates than the game's own: the remembered count is not this data's");
}

void warnings() {
    auto at = [](uint32_t added) { return room::tally(table(12454 + added, 13000), owners({{12455, added, "War Horse"}}), true, std::nullopt); };
    // 546 free: under 10 % is under 54.6 left
    check(!room::low(at(491)), "55 left of 546: no warning");
    check(room::low(at(492)), "54 left of 546: warning");
    equal(room::warning(at(492)),
          "templates: almost full: 54 left of the 546 the game leaves free; most used by War Horse 492. A template that does not fit is refused",
          "the warning names the largest contributors");
    check(room::low(at(546)) && at(546).left() == 0, "full");
    equal(room::warning(room::tally(table(12990, 13000), owners({{1, 20, "War Horse"}}), false, std::nullopt)),
          "templates: almost full: 10 left of 13000 places; most used by War Horse 20. A template that does not fit is refused",
          "without the game's own, only what is measured");
    // Without the game's own, the free room is at least what is left plus what Kiln's mods use: a share under a tenth of
    // that is under a tenth of the real room too.
    check(room::low(room::tally(table(12990, 13000), owners({{1, 500, "War Horse"}}), false, std::nullopt)), "10 of at least 510");
    check(!room::low(room::tally(table(12990, 13000), owners({{1, 20, "War Horse"}}), false, std::nullopt)), "10 of at least 30");
    // the table's own size, never 13,000
    check(!room::low(room::tally(table(12454, 20000), owners({}), true, std::nullopt)), "a larger table");
}

void refusal() {
    const room::Room r = room::tally(table(12454 + 312, 13000), owners(example()), true, std::nullopt);
    equal(room::users(r), "; used by War Horse 190, More Spells 80, Bears 20, Ants 12, Crows 6, Doors 4", "the refusal says how many each mod uses");
    equal(room::users(room::tally(table(12, 13000), owners({}), true, std::nullopt)), "", "nobody: nothing added to the refusal");
    std::vector<Owner> many;
    static const char* const names[] = {"m00", "m01", "m02", "m03", "m04", "m05", "m06", "m07", "m08", "m09", "m10", "m11", "m12", "m13"};
    for (uint32_t i = 0; i < 14; ++i) many.push_back({1 + i * 20, 20 - i, names[i]});
    const std::string s = room::users(room::tally(table(280, 13000), owners(many), true, std::nullopt));
    check(s.find("m00 20") != std::string::npos && s.find("m11 9") != std::string::npos && s.find("m12") == std::string::npos &&
              s.find("2 others 15") != std::string::npos,
          "a long list ends in the others: " + s);
}

// Once per process when nothing changed since the last world; again when the number changed.
void saying() {
    room::Voice voice;
    auto at = [](uint32_t added) { return room::tally(table(12454 + added, 13000), owners({{12455, added, "War Horse"}}), true, std::nullopt); };
    const room::Said first = voice.say(at(10));
    check(first.line && !first.warning, "the first world: one line, no warning");
    check(!voice.say(at(10)).line, "a second world with the same numbers: nothing");
    check(voice.say(at(11)).line.has_value(), "the number changed: the line again");
    const room::Said low = voice.say(at(500));
    check(low.line && low.warning, "almost full: line and warning");
    const room::Said again = voice.say(at(500));
    check(!again.line && !again.warning, "the same again: nothing");
    check(voice.say(at(501)).warning.has_value(), "fuller: the warning again");

    // the count settles before it is said: two looks with the same count
    room::Settle s;
    check(!s.look(10), "first look at a world's table");
    check(s.look(10), "unchanged at the next look: said");
    check(!s.look(10), "said once");
    check(!s.look(12), "changed: wait until it holds");
    check(s.look(12), "... then say it");
    s.reset();
    check(!s.look(12) && s.look(12), "a new world is looked at again");
}

void remembering() {
    check(!room::remembered("", "aa"), "nothing stored");
    check(!room::remembered("not json", "aa"), "a broken file is no count");
    check(!room::remembered("{\"format\":1,\"game\":{\"aa\":\"12\"}}", "aa"), "not a number");
    const std::string one = room::remember("", "aa", 12460);
    check(room::remembered(one, "aa") == std::optional<uint64_t>(12460) && !room::remembered(one, "bb"), "kept per build");
    const std::string lower = room::remember(one, "aa", 12454);
    check(room::remembered(lower, "aa") == std::optional<uint64_t>(12454), "a cleaner start's smaller count replaces it");
    equal(room::remember(lower, "aa", 12500), "", "a larger one does not (data with something unrecorded in it): nothing to write");
    check(room::remembered(room::remember(lower, "bb", 7), "aa") == std::optional<uint64_t>(12454), "another build's is added beside it");
}

void budget() {
    const room::Room r = room::tally(table(12454 + 250, 13000), owners({{12455, 200, "War Horse"}, {12655, 50, "other loaders", true}}), true, std::nullopt);
    const room::Counts c = room::counts(r);
    check(c.known && c.capacity == 13000 && c.game == 12454 && c.mods == 200 && c.loaders == 50, "the budget's four numbers");
    check(c.capacity - c.game - c.mods - c.loaders == 296, "what is free is what is left");
    check(!room::counts(room::tally(table(100, 13000), owners({}), false, std::nullopt)).known, "not known: never reported as free");
}

}  // namespace

int main() {
    reading();
    counting();
    unrecorded();
    warnings();
    refusal();
    saying();
    remembering();
    budget();
    if (g_failed) {
        std::printf("template-room-test: %d FAILED\n", g_failed);
        return 1;
    }
    std::printf("template-room-test: ok\n");
    return 0;
}
