// SPDX-License-Identifier: MIT
// kiln.content: the room left for creatures (creature_room.h: templates and action sequences), on the host. Made-up world
// storages with the game's layout (a registry holding the TemplateInfo count and capacity and the GUID -> TemplateInfo map;
// a u32-keyed map as the ActionSequenceRegistry's), made-up mods and loaders: what is read, who each entry is counted to,
// the lines kiln.log gets and when, the warnings (as the launcher's Doctor reads them) and the refusal's words.
#include "../creature_room.h"

#include <cstdio>
#include <cstring>
#include <fstream>

namespace room = kc::gd::room;

namespace {

int g_failed = 0;
void check(bool ok, const std::string& what) {
    if (!ok) std::printf("FAIL %s\n", what.c_str()), ++g_failed;
}
constexpr bool kRecorded = true, kUnknown = false;  // every loader's additions are known, or not
void same(const std::string& got, const std::string& want, const std::string& what) {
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
constexpr room::Layout kLayout{/*storage*/ 0x40, /*array*/ 0x280, /*count*/ 8, /*cap*/ 0x10, /*record*/ 0xa8};
struct World {
    std::vector<uint8_t> world = std::vector<uint8_t>(0x100), registry = std::vector<uint8_t>(0x500), infos;
    World(uint32_t templates, uint64_t cap, uint32_t first = 1, size_t record = kLayout.record) {
        // sized to the array exactly: the sanitizer sees a read past it
        infos.resize(std::max<size_t>(templates, 1) * record, 0xee);
        for (uint32_t i = 0; i < templates; ++i) {
            const room::Guid g = guid(first + i);
            std::memcpy(&infos[i * record], g.data(), 16);
        }
        put(world, kLayout.storage, reinterpret_cast<uintptr_t>(registry.data()));
        put(registry, kLayout.tmpl_array, reinterpret_cast<uintptr_t>(infos.data()));
        put(registry, kLayout.tmpl_array + kLayout.count, uint64_t{templates});
        put(registry, kLayout.tmpl_array + kLayout.cap, cap);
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

// The ActionSequenceRegistry's map: u32 keys, `slots` of them, `count` kept at +0x54.
constexpr room::MapLayout kSeqLayout{/*cap*/ 0x10, /*count*/ 0x54, /*bits*/ 8, /*keys*/ 0x28};
struct SeqMap {
    std::vector<uint8_t> header = std::vector<uint8_t>(0x80);
    std::vector<uint64_t> bits;
    std::vector<uint32_t> keys;
    SeqMap(uint32_t count, uint64_t slots, uint32_t first = 1) : bits((slots + 63) / 64), keys(slots) {
        for (uint32_t i = 0; i < count; ++i) {
            const uint64_t at = (i * 3ull + 2) % slots;
            keys[at] = first + i;
            bits[at >> 6] |= 1ull << (at & 63);
        }
        World::put(header, kSeqLayout.cap, slots);
        World::put(header, kSeqLayout.count, count);
        World::put(header, kSeqLayout.bits, reinterpret_cast<uintptr_t>(bits.data()));
        World::put(header, kSeqLayout.keys, reinterpret_cast<uintptr_t>(keys.data()));
    }
    uintptr_t address() const { return reinterpret_cast<uintptr_t>(header.data()); }
};
room::Ids ids(uint32_t count, uint64_t slots) {
    SeqMap m(count, slots);
    room::Ids out;
    check(room::read_ids(kRead, m.address(), kSeqLayout, &out), "a sequence map is read");
    return out;
}

room::Table table(uint32_t templates, uint64_t cap) {
    World w(templates, cap);
    room::Table t;
    check(room::read_table(kRead, w.address(), kLayout, &t), "a world's table is read");
    return t;
}

// Templates (or sequence ids) [from, from + n) belong to `who`.
struct Owner {
    uint32_t from, n;
    const char* who;
    bool loader = false;
};
std::map<uint32_t, room::Added> id_owners(const std::vector<Owner>& list) {
    std::map<uint32_t, room::Added> out;
    for (const Owner& o : list)
        for (uint32_t i = 0; i < o.n; ++i) out.emplace(o.from + i, room::Added{o.who, o.loader});
    return out;
}
std::map<room::Guid, room::Added> owners(const std::vector<Owner>& list) {
    std::map<room::Guid, room::Added> out;
    for (const auto& [n, who] : id_owners(list)) out.emplace(guid(n), who);
    return out;
}

void reading() {
    const room::Table t = table(12766, 13000);
    check(t.cap == 13000 && t.guids.size() == 12766 && t.guids.back() == guid(12766), "capacity and every template, from the table itself");
    check(table(20, 64).cap == 64, "another size of table is read as it is (no size is assumed)");
    check(table(0, 13000).guids.empty(), "an empty table");
    {
        World w(10, 13000);
        World::put(w.registry, kLayout.tmpl_array + kLayout.cap, uint64_t{9});
        room::Table x;
        check(!room::read_table(kRead, w.address(), kLayout, &x), "more templates than places: not a table");
    }
    {
        World w(10, 13000);
        World::put(w.world, kLayout.storage, uintptr_t{0});
        room::Table x;
        check(!room::read_table(kRead, w.address(), kLayout, &x), "no storage: nothing is read");
        room::Layout off = kLayout;
        off.count = -1;
        check(!room::read_table(kRead, w.address(), off, &x), "an offset this build did not verify: nothing is read");
    }
    {
        World w(10, 13000);
        uintptr_t array = 0;
        uint64_t count = 0, cap = 0;
        check(room::template_count(kRead, w.address(), kLayout, &array, &count, &cap) && count == 10 && cap == 13000 && array,
              "the count alone");
    }
    {
        room::Layout wide = kLayout;
        wide.record = 0x1f8;
        World w(100, 13000, 1, 0x1f8);
        room::Table x;
        check(room::read_table(kRead, w.address(), wide, &x) && x.guids.size() == 100 && x.guids.back() == guid(100), "records of another size");
        wide.record = 8;
        check(!room::read_table(kRead, w.address(), wide, &x), "a record smaller than its GUID: nothing is read");
        const room::Reader torn = [](uintptr_t at, void* out, size_t n) { return n <= 1024 && kRead(at, out, n); };
        check(!room::read_table(torn, w.address(), kLayout, &x), "records that cannot be read: no table");
    }
    // what was read is the table only when its GUIDs are templates
    const room::Table known = table(1000, 13000);
    const auto first = [](uint32_t n) {
        std::set<room::Guid> out;
        for (uint32_t i = 1; i <= n; ++i) out.insert(guid(i));
        return out;
    };
    check(room::plausible(known, first(1000)), "every GUID a template of the game data");
    check(room::plausible(known, first(990)), "a few the game data does not list are no worry");
    check(!room::plausible(known, first(900)), "something else was read: nothing is said");
    room::Table twice = known;
    twice.guids[5] = twice.guids[6];
    check(!room::plausible(twice, first(1000)), "a template twice is no table");
    // the game's 2,170 sequences in 8,192 slots: half of them are its room
    const room::Ids q = ids(2170, 8192);
    check(q.cap == 4096 && q.keys.size() == 2170, "a sequence map's room is half its slots");
    {
        SeqMap m(10, 64);
        World::put(m.header, kSeqLayout.count, uint32_t{11});
        room::Ids x;
        uint32_t n = 0;
        check(room::id_count(kRead, m.address(), kSeqLayout, &n) && n == 11, "the count alone");
        check(!room::read_ids(kRead, m.address(), kSeqLayout, &x), "a map that does not hold its count");
        World::put(m.header, kSeqLayout.count, uint32_t{10});
        World::put(m.header, kSeqLayout.cap, uint64_t{48});
        check(!room::read_ids(kRead, m.address(), kSeqLayout, &x), "a map capacity that is no power of two");
        room::MapLayout off = kSeqLayout;
        off.count = -1;
        check(!room::read_ids(kRead, m.address(), off, &x), "an offset this build did not verify");
    }
}

// The owner's example: 12,454 of the game's own, 13,000 places, War Horse 190, More Spells 80, four others 42.
std::vector<Owner> example() {
    return {{12455, 190, "War Horse"}, {12645, 80, "More Spells"}, {12725, 20, "Bears"}, {12745, 12, "Ants"}, {12757, 6, "Crows"}, {12763, 4, "Doors"}};
}

void counting() {
    const room::Table t = table(12454 + 312, 13000);
    const room::Room r = room::tally(t, owners(example()), kRecorded);
    check(r.game && *r.game == 12454 && r.added() == 312 && r.left() == 234, "the game's own is what nobody added");
    same(room::line(r), "creature room: mods use 312 of the 546 templates the game leaves free (War Horse 190, More Spells 80, 4 others 42); 234 left",
          "the line");
    // the same templates listed by the mods in another order give the same line
    std::vector<Owner> back = example();
    std::reverse(back.begin(), back.end());
    same(room::line(room::tally(t, owners(back), kRecorded)), room::line(r), "load order does not change the line");
    // two claims of one template count it once (the first answer is taken)
    std::vector<Owner> twice = example();
    twice.push_back({12455, 190, "Copy Cat"});
    check(room::tally(t, owners(twice), kRecorded).added() == 312, "no template counts twice");
    // three or fewer contributors are all named
    same(room::line(room::tally(table(12454 + 6, 13000), owners({{12455, 1, "B"}, {12456, 3, "C"}, {12459, 2, "A"}}), kRecorded)),
          "creature room: mods use 6 of the 546 templates the game leaves free (C 3, A 2, B 1); 540 left", "three are all named, largest first");
    same(room::line(room::tally(table(12454, 13000), owners({}), kRecorded)),
          "creature room: mods use 0 of the 546 templates the game leaves free; 546 left", "no mod adds any");
    // what a loader added without a name is one entry
    const room::Room l = room::tally(table(12454 + 50, 13000), owners({{12455, 40, "other loaders", true}, {12495, 10, "eml:bears", true}}),
                                     kRecorded);
    same(room::line(l), "creature room: mods use 50 of the 546 templates the game leaves free (other loaders 40, eml:bears 10); 496 left",
          "what loaders added");
    check(l.loaders() == 50, "the loaders' share is told apart from Kiln's mods'");
}

// Another loader may have changed the game's data and kept no record.
void unrecorded() {
    const room::Table t = table(12454 + 200 + 58, 13000);
    const std::vector<Owner> known{{12455 + 58, 150, "War Horse"}, {12455 + 58 + 150, 50, "More Spells"}};
    const room::Room unknown = room::tally(t, owners(known), kUnknown);
    check(!unknown.game, "the game's own is not known then");
    same(room::line(unknown),
          "creature room: 12,712 of 13,000 places for templates used, 288 left, known mods use 200 (War Horse 150, More Spells 50). What "
          "other loaders may have added cannot be told apart from the game's own",
          "nothing that is not measured, and nobody blamed for the rest");
    same(room::line(room::tally(table(100, 13000), owners({}), kUnknown)),
          "creature room: 100 of 13,000 places for templates used, 12,900 left, no mod is known to add any. What other loaders may have "
          "added cannot be told apart from the game's own",
          "no known mod either");
}

void warnings() {
    auto at = [](uint32_t added) { return room::tally(table(12454 + added, 13000), owners({{12455, added, "War Horse"}}), kRecorded); };
    // 546 free: under 10 % is under 54.6 left
    check(!room::low(at(491)), "55 left of 546: no warning");
    check(room::low(at(492)), "54 left of 546: warning");
    same(room::warning(at(492)),
          "creature room: almost full: 54 templates left of the 546 the game leaves free; most used by War Horse 492. A template that does "
          "not fit is refused",
          "the warning names the largest contributors");
    check(room::low(at(546)) && at(546).left() == 0, "full");
    same(room::warning(room::tally(table(13000, 13000), owners({{12455, 300, "A"}, {12755, 100, "B"}, {12855, 80, "C"}, {12935, 66, "D"}}), kRecorded)),
          "creature room: almost full: 0 templates left of the 546 the game leaves free; most used by A 300, B 100, C 80, D 66. A template "
          "that does not fit is refused",
          "a full table: every mod's share");
    same(room::warning(room::tally(table(12990, 13000), owners({{1, 20, "War Horse"}}), kUnknown)),
          "creature room: almost full: 10 templates left of 13,000 places; most used by War Horse 20. A template that does not fit is "
          "refused",
          "without the game's own, only what is measured");
    // Without the game's own, the free room is at least what is left plus what Kiln's mods use: a share under a tenth of
    // that is under a tenth of the real room too.
    check(room::low(room::tally(table(12990, 13000), owners({{1, 500, "War Horse"}}), kUnknown)), "10 of at least 510");
    check(!room::low(room::tally(table(12990, 13000), owners({{1, 20, "War Horse"}}), kUnknown)), "10 of at least 30");
    // the table's own size, never 13,000
    check(!room::low(room::tally(table(12454, 20000), owners({}), kRecorded)), "a larger table");
}

void refusal() {
    const room::Room r = room::tally(table(12454 + 312, 13000), owners(example()), kRecorded);
    same(room::users(r), "; used by War Horse 190, More Spells 80, Bears 20, Ants 12, Crows 6, Doors 4", "the refusal says how many each mod uses");
    same(room::users(room::tally(table(12, 13000), owners({}), kRecorded)), "", "nobody: nothing added to the refusal");
    std::vector<Owner> many;
    static const char* const names[] = {"m00", "m01", "m02", "m03", "m04", "m05", "m06", "m07", "m08", "m09", "m10", "m11", "m12", "m13"};
    for (uint32_t i = 0; i < 14; ++i) many.push_back({1 + i * 20, 20 - i, names[i]});
    const std::string s = room::users(room::tally(table(280, 13000), owners(many), kRecorded));
    check(s.find("m00 20") != std::string::npos && s.find("m11 9") != std::string::npos && s.find("m12") == std::string::npos &&
              s.find("2 others 15") != std::string::npos,
          "a long list ends in the others: " + s);
}

// Both tables: War Horse's creatures with bodies of their own take about 8 action sequences for each template.
room::Room sequences(std::vector<Owner> list, uint32_t added, bool recorded = kRecorded) {
    return room::tally(ids(2170 + added, 8192), id_owners(list), recorded);
}
void both() {
    const room::Room t = room::tally(table(12454 + 312, 13000), owners(example()), kRecorded);
    const std::vector<Owner> q = {{2171, 1020, "War Horse"}, {3191, 96, "More Spells"}, {3287, 88, "Bears"}};
    const room::Room s = sequences(q, 1204);
    check(s.what == room::What::Sequences && s.game == std::optional<uint64_t>(2170) && s.added() == 1204 && s.left() == 722,
          "the sequences' numbers");
    same(room::line(t, &s),
          "creature room: mods use 312 of the 546 templates and 1,204 of the 1,926 action sequences the game leaves free (templates / "
          "action sequences: War Horse 190 / 1,020, More Spells 80 / 96, 4 others 42 / 88); 234 templates and 722 action sequences left; "
          "action sequences run out first",
          "the line with both");
    // templates shorter than sequences
    const room::Room t2 = room::tally(table(12454 + 500, 13000), owners({{12455, 500, "Deco"}}), kRecorded);
    const room::Room s2 = sequences({{2171, 100, "Deco"}}, 100);
    same(room::line(t2, &s2),
          "creature room: mods use 500 of the 546 templates and 100 of the 1,926 action sequences the game leaves free (templates / "
          "action sequences: Deco 500 / 100); 46 templates and 1,826 action sequences left; templates run out first",
          "templates run out first");
    const room::Room t0 = room::tally(table(12454, 13000), owners({}), kRecorded);
    const room::Room s0 = sequences({}, 0);
    same(room::line(t0, &s0),
          "creature room: mods use 0 of the 546 templates and 0 of the 1,926 action sequences the game leaves free; 546 templates and "
          "1,926 action sequences left",
          "nothing added: nothing runs out first");
    // one table known, the other not
    const room::Room u = sequences({}, 40, kUnknown);
    same(room::line(t0, &u),
          "creature room: mods use 0 of the 546 templates the game leaves free; 546 left; 2,210 of 4,096 places for action sequences "
          "used, 1,886 left, no mod is known to add any. What other loaders may have added cannot be told apart from the game's own",
          "each table says what it knows");
    // warnings: each table on its own
    room::Voice v;
    const room::Room s3 = sequences({{2171, 1800, "War Horse"}}, 1800);
    const room::Said said = v.say(t0, &s3);
    check(said.line && said.warnings.size() == 1, "one warning: the sequences");
    same(said.warnings.empty() ? "" : said.warnings[0],
          "creature room: almost full: 126 action sequences left of the 1,926 the game leaves free; most used by War Horse 1,800. An "
          "action sequence that does not fit is refused",
          "the sequence warning");
    check(v.say(t2, &s3).warnings.size() == 1, "the templates' warning, the sequences' already said");
    check(v.say(t0, &s3).warnings.empty(), "nothing new");
    same(room::users(s3), "; used by War Horse 1,800", "a refused sequence names the users too");
    const room::Counts c = room::counts(s);
    check(c.known && c.capacity == 4096 && c.game == 2170 && c.mods == 1204 && c.loaders == 0, "the sequence budget");
}

void reporting() {
    const room::Room t = room::tally(table(12454 + 270, 13000), owners({{12455, 190, "War Horse"}, {12645, 80, "More Spells"}}), kRecorded);
    std::vector<std::string> r = room::report(t);
    check(r.size() == 5, "the line, a heading, a row per mod, the table");
    same(r.size() == 5 ? r[2] + "|" + r[3] + "|" + r[4] : "",
          "  War Horse: 190|  More Spells: 80|templates: 13,000 places, 12,454 the game's own, 12,724 used, 276 left", "the list by mod");
    const room::Room s = sequences({{2171, 1020, "War Horse"}}, 1020);
    r = room::report(t, &s);
    check(r.size() == 6, "both tables");
    same(r.size() == 6 ? r[1] + "|" + r[2] + "|" + r[3] + "|" + r[5] : "",
          "by mod (templates / action sequences):|  War Horse: 190 / 1,020|  More Spells: 80 / 0|action sequences: 4,096 places, 2,170 the "
          "game's own, 3,190 used, 906 left",
          "both, by mod");
}

// Once per process when nothing changed since the last world; again when the number changed.
void saying() {
    room::Voice voice;
    auto at = [](uint32_t added) { return room::tally(table(12454 + added, 13000), owners({{12455, added, "War Horse"}}), kRecorded); };
    const room::Said first = voice.say(at(10));
    check(first.line && first.warnings.empty(), "the first world: one line, no warning");
    check(!voice.say(at(10)).line, "a second world with the same numbers: nothing");
    check(voice.say(at(11)).line.has_value(), "the number changed: the line again");
    const room::Said low = voice.say(at(500));
    check(low.line && low.warnings.size() == 1, "almost full: line and warning");
    const room::Said again = voice.say(at(500));
    check(!again.line && again.warnings.empty(), "the same again: nothing");
    check(voice.say(at(501)).warnings.size() == 1, "fuller: the warning again");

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

// The launcher's Doctor and the support report read the warning. kiln-manage's test (doctor/creature_room.rs) reads the same file,
// so neither side's words can change alone.
void doctor(const char* file) {
    std::string made;
    const auto one = [&](uint32_t used, uint64_t cap, std::vector<Owner> list, bool recorded) {
        made += room::warning(room::tally(table(used, cap), owners(list), recorded)) + "\n";
    };
    one(12946, 13000, {{12455, 492, "War Horse"}}, kRecorded);
    made += room::warning(sequences({{2171, 1800, "War Horse"}}, 1800)) + "\n";
    one(12999, 13000, {}, kUnknown);
    one(13000, 13000, {{12455, 400, "War Horse"}, {12855, 100, "More Spells"}, {12955, 30, "Bears"}, {12985, 16, "Ants"}}, kRecorded);
    {  // Kiln's larger table (gamedata.template_room): its room is not the game's
        room::Room r = room::tally(table(12454 + 3540, 16384), owners({{12455, 3540, "War Horse"}}), kRecorded);
        r.larger = true;
        made += room::warning(r) + "\n";
    }
    {  // an action sequence list Kiln made bigger and then could not again: the room is that list's
        room::Room r = room::tally(ids(2170 + 5500, 16384), id_owners({{2171, 5500, "Bears"}}), kRecorded);
        r.grown = true;
        made += room::warning(r) + "\n";
    }
    std::ifstream f(file, std::ios::binary);
    const std::string held((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
    same(made, held, "the warnings are those of creature_room_warnings.txt (change it with kiln-manage's reader)");
}

void budget() {
    const room::Room r = room::tally(table(12454 + 250, 13000), owners({{12455, 200, "War Horse"}, {12655, 50, "other loaders", true}}), kRecorded);
    const room::Counts c = room::counts(r);
    check(c.known && c.capacity == 13000 && c.game == 12454 && c.mods == 200 && c.loaders == 50, "the budget's four numbers");
    check(c.capacity - c.game - c.mods - c.loaders == 296, "what is free is what is left");
    check(!room::counts(room::tally(table(100, 13000), owners({}), kUnknown)).known, "not known: never reported as free");
}

// A list Kiln makes bigger when it is needed: nothing runs out, and the budget says what it can grow to.
void grows() {
    const room::Room t = room::tally(table(12454 + 312, 13000), owners(example()), kRecorded);
    const std::vector<Owner> q = {{2171, 1900, "War Horse"}, {4071, 20, "More Spells"}};
    room::Room s = sequences(q, 1920);
    check(room::low(s), "a fixed list with 6 left is low");
    s.grows_to = 8388608;
    check(!room::low(s), "a list that grows never is");
    same(room::line(t, &s),
         "creature room: mods use 312 of the 546 templates the game leaves free (War Horse 190, More Spells 80, 4 others 42); 234 left; "
         "mods use 1,920 action sequences (War Horse 1,900, More Spells 20); Kiln makes the list bigger when they need more",
         "the line: no room left to count for the sequences, and nothing runs out first");
    room::Voice voice;
    const room::Said said = voice.say(t, &s);
    check(said.line && said.warnings.empty(), "no warning for it");
    const std::vector<std::string> rows = room::report(t, &s);
    check(rows.back() == "action sequences: 4,096 places now (more when needed), 2,170 the game's own, 4,090 used, 6 left",
          "kiln.templates: " + rows.back());
    const room::Counts c = room::counts(s);
    check(c.known && c.capacity == 8388608 && c.game == 2170 && c.mods == 1920, "the budget is what it can grow to");
    room::Room u = sequences(q, 1920, kUnknown);
    u.grows_to = 8388608;
    same(room::line(t, &u).substr(room::line(t).size()),
         "; 4,090 action sequences in this world, of which known mods use 1,920 action sequences (War Horse 1,900, More Spells 20); "
         "Kiln makes the list bigger when they need more. What other loaders may have added cannot be told apart from the game's own",
         "the game's own not known");
}

// Both lists bigger in one world (a start with many creature mods): Kiln's template table of 16,384 places and an action
// sequence list Kiln has grown.
void both_bigger() {
    const auto templates = [](uint32_t bears, uint32_t ants, bool recorded = kRecorded) {
        room::Room r = room::tally(table(12454 + bears + ants, 16384), owners({{12455, bears, "Bears"}, {12455 + bears, ants, "Ants"}}), recorded);
        r.larger = true;
        return r;
    };
    // a list of 16,384 slots has room for 8,192; grows_to 0: the next growth was refused
    const auto grown = [](uint32_t bears, uint32_t ants, uint64_t grows_to, bool recorded = kRecorded) {
        room::Room r = room::tally(ids(2170 + bears + ants, 16384), id_owners({{2171, bears, "Bears"}, {2171 + bears, ants, "Ants"}}), recorded);
        r.grown = true, r.grows_to = grows_to;
        return r;
    };
    const room::Room t = templates(900, 100), s = grown(4800, 200, 8388608);
    const std::string both = "creature room: mods use 1,000 of the 3,930 templates the larger table leaves free (Bears 900, Ants 100); 2,930 left; "
                             "mods use 5,000 action sequences (Bears 4,800, Ants 200); Kiln makes the list bigger when they need more";
    same(room::line(t, &s), both, "both bigger: the line");
    room::Voice voice;
    const room::Said said = voice.say(t, &s);
    check(said.line && said.warnings.empty(), "both bigger, room left: no warning");
    const std::vector<std::string> rows = room::report(t, &s);
    check(rows.size() == 6, "both bigger: the line, a heading, two mods, two tables");
    if (rows.size() == 6) {
        same(rows[1] + "|" + rows[2] + "|" + rows[3], "by mod (templates / action sequences):|  Bears: 900 / 4,800|  Ants: 100 / 200",
             "both bigger: by mod");
        same(rows[4], "templates: 16,384 places, 12,454 the game's own, 13,454 used, 2,930 left", "both bigger: the template table");
        same(rows[5], "action sequences: 8,192 places now (more when needed), 2,170 the game's own, 7,170 used, 1,022 left",
             "both bigger: the sequence list");
    }
    const room::Counts ct = room::counts(t), cs = room::counts(s);
    check(ct.known && ct.capacity == 16384 && ct.game == 12454 && ct.mods == 1000 && ct.loaders == 0, "both bigger: the template budget");
    check(cs.known && cs.capacity == 8388608 && cs.game == 2170 && cs.mods == 5000 && cs.loaders == 0, "both bigger: the sequence budget");

    // templates run short there, sequences never do
    const room::Room t2 = templates(3440, 100);
    const room::Said short_of = voice.say(t2, &s);
    check(short_of.warnings.size() == 1, "one warning: the templates");
    same(short_of.warnings.empty() ? "" : short_of.warnings[0],
         "creature room: almost full: 390 templates left of the 3,930 the larger table leaves free; most used by Bears 3,440, Ants 100. A "
         "template that does not fit is refused",
         "its room is the larger table's");

    // the list grew once and cannot again: what is left is that list's, not what the game left
    const room::Room s2 = grown(5400, 100, 0);
    same(room::line(t, &s2),
         "creature room: mods use 1,000 of the 3,930 templates the larger table leaves free (Bears 900, Ants 100); 2,930 left; mods use "
         "5,500 of the 6,022 action sequences the larger table leaves free (Bears 5,400, Ants 100); 522 left",
         "a refused second growth: the line");
    check(voice.say(t2, &s2).warnings.size() == 1, "the sequences' warning, the templates' already said");
    check(room::counts(s2).capacity == 8192, "the budget is that list's own size then");
    const room::Room game_templates = room::tally(table(12454 + 312, 13000), owners(example()), kRecorded);
    same(room::line(game_templates, &s2),
         "creature room: mods use 312 of the 546 templates the game leaves free (War Horse 190, More Spells 80, 4 others 42); 234 left; "
         "mods use 5,500 of the 6,022 action sequences the larger table leaves free (Bears 5,400, Ants 100); 522 left",
         "only the list bigger: each says whose room it is");

    // only the template table bigger, the list the game's (a build where it cannot grow)
    const room::Room s3 = sequences({{2171, 100, "Bears"}}, 100);
    same(room::line(t, &s3),
         "creature room: mods use 1,000 of the 3,930 templates the larger table leaves free (Bears 900, Ants 100); 2,930 left; mods use 100 "
         "of the 1,926 action sequences the game leaves free (Bears 100); 1,826 left",
         "only the template table bigger");

    // another loader kept no record: nothing is said to be free, and the reason stands once at the end
    const room::Room tu = templates(900, 100, kUnknown), su = grown(4800, 200, 8388608, kUnknown);
    same(room::line(tu, &su),
         "creature room: 13,454 of 16,384 places for templates used, 2,930 left, known mods use 1,000 (Bears 900, Ants 100); 7,170 action "
         "sequences in this world, of which known mods use 5,000 action sequences (Bears 4,800, Ants 200); Kiln makes the list bigger when "
         "they need more. What other loaders may have added cannot be told apart from the game's own",
         "both bigger, the game's own not known");
}

}  // namespace

int main(int argc, char** argv) {
    reading();
    counting();
    both();
    reporting();
    unrecorded();
    warnings();
    refusal();
    saying();
    budget();
    grows();
    both_bigger();
    doctor(argc > 1 ? argv[1] : "");
    if (g_failed) {
        std::printf("creature-room-test: %d FAILED\n", g_failed);
        return 1;
    }
    std::printf("creature-room-test: ok\n");
    return 0;
}
