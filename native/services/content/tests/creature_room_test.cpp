// SPDX-License-Identifier: MIT
// kiln.content: the room left for creatures (creature_room.h: templates and action sequences), on the host. Made-up world
// storages with the game's layout (a registry holding the TemplateInfo count and capacity and the GUID -> TemplateInfo map;
// a u32-keyed map as the ActionSequenceRegistry's), made-up mods and loaders: what is read, who each entry is counted to,
// the lines kiln.log gets and when, the warnings, the refusal's words, and the remembered count of the game's own.
#include "../creature_room.h"

#include <cstdio>
#include <cstring>

namespace room = kc::gd::room;

namespace {

int g_failed = 0;
void check(bool ok, const std::string& what) {
    if (!ok) std::printf("FAIL %s\n", what.c_str()), ++g_failed;
}
using room::Record;
constexpr auto kJournal = Record::Journal;
constexpr auto kUnknown = Record::Unknown;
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
constexpr room::Layout kLayout{/*storage*/ 0x40, /*array*/ 0x280, /*count*/ 8, /*cap*/ 0x10};
constexpr size_t kRecord = 0xa8;  // the game's TemplateInfo today; the reader is not told
struct World {
    std::vector<uint8_t> world = std::vector<uint8_t>(0x100), registry = std::vector<uint8_t>(0x500), infos;
    World(uint32_t templates, uint64_t cap, uint32_t first = 1, size_t record = kRecord) {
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

const room::Known kTemplate = [](const room::Guid& g) { return number(g) >= 1 && g[15] == 0x5a; };
room::Table table(uint32_t templates, uint64_t cap) {
    World w(templates, cap);
    room::Table t;
    check(room::read_table(kRead, w.address(), kLayout, kTemplate, &t), "a world's table is read");
    return t;
}

// Templates (or sequence ids) [from, from + n) belong to `who`.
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
room::ClassifyId id_owners(std::vector<Owner> list) {
    return [list](uint32_t id) -> std::optional<room::Added> {
        for (const Owner& o : list)
            if (id >= o.from && id < o.from + o.n) return room::Added{o.who, o.loader};
        return std::nullopt;
    };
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
        check(!room::read_table(kRead, w.address(), kLayout, kTemplate, &x), "more templates than places: not a table");
    }
    {
        World w(10, 13000);
        World::put(w.world, kLayout.storage, uintptr_t{0});
        room::Table x;
        check(!room::read_table(kRead, w.address(), kLayout, kTemplate, &x), "no storage: nothing is read");
        room::Layout off = kLayout;
        off.count = -1;
        check(!room::read_table(kRead, w.address(), off, kTemplate, &x), "an offset this build did not verify: nothing is read");
    }
    {
        World w(10, 13000);
        uintptr_t array = 0;
        uint64_t count = 0, cap = 0;
        check(room::template_count(kRead, w.address(), kLayout, &array, &count, &cap) && count == 10 && cap == 13000 && array,
              "the count alone");
    }
    // the record size is found in what is read: today's, a smaller and a larger one, and one that is three of another
    for (const size_t record : {size_t{0x40}, size_t{0xa8}, size_t{0xf0}, size_t{0x1f8}}) {
        World w(100, 13000, 1, record);
        room::Table x;
        check(room::read_table(kRead, w.address(), kLayout, kTemplate, &x) && x.guids.size() == 100 && x.guids.back() == guid(100),
              "records of another size are read: " + std::to_string(record));
    }
    {
        World w(100, 13000);
        room::Table x;
        check(!room::read_table(kRead, w.address(), kLayout, [](const room::Guid&) { return false; }, &x),
              "no step reads as templates: nothing is said");
        World one(1, 13000);
        check(room::read_table(kRead, one.address(), kLayout, kTemplate, &x) && x.guids == std::vector<room::Guid>{guid(1)}, "one template");
    }
    // what was read is the table only when its GUIDs are templates
    const room::Table known = table(1000, 13000);
    const auto first = [](uint32_t n) { return [n](const room::Guid& g) { return number(g) >= 1 && number(g) <= n; }; };
    check(room::plausible(known, first(1000)), "every GUID a known template");
    check(room::plausible(known, first(990)), "a few the game data does not list are no worry");
    check(!room::plausible(known, first(900)), "another record size reads something else: nothing is said");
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
    const room::Room r = room::tally(t, owners(example()), kJournal, std::nullopt);
    check(r.game && *r.game == 12454 && r.added() == 312 && r.left() == 234, "the game's own is what nobody added");
    same(room::line(r), "creature room: mods use 312 of the 546 templates the game leaves free (War Horse 190, More Spells 80, 4 others 42); 234 left",
          "the line");
    // the same templates listed by the mods in another order give the same line
    std::vector<Owner> back = example();
    std::reverse(back.begin(), back.end());
    same(room::line(room::tally(t, owners(back), kJournal, std::nullopt)), room::line(r), "load order does not change the line");
    // two claims of one template count it once (the first answer is taken)
    std::vector<Owner> twice = example();
    twice.push_back({12455, 190, "Copy Cat"});
    check(room::tally(t, owners(twice), kJournal, std::nullopt).added() == 312, "no template counts twice");
    // three or fewer contributors are all named
    same(room::line(room::tally(table(12454 + 6, 13000), owners({{12455, 1, "B"}, {12456, 3, "C"}, {12459, 2, "A"}}), kJournal, std::nullopt)),
          "creature room: mods use 6 of the 546 templates the game leaves free (C 3, A 2, B 1); 540 left", "three are all named, largest first");
    same(room::line(room::tally(table(12454, 13000), owners({}), kJournal, std::nullopt)),
          "creature room: mods use 0 of the 546 templates the game leaves free; 546 left", "no mod adds any");
    // what a loader added without a name is one entry
    const room::Room l = room::tally(table(12454 + 50, 13000), owners({{12455, 40, "other loaders", true}, {12495, 10, "eml:bears", true}}),
                                     kJournal, std::nullopt);
    same(room::line(l), "creature room: mods use 50 of the 546 templates the game leaves free (other loaders 40, eml:bears 10); 496 left",
          "what loaders added");
    check(l.loaders() == 50, "the loaders' share is told apart from Kiln's mods'");
}

// Another loader changed the game's data and kept no record.
void unrecorded() {
    const room::Table t = table(12454 + 200 + 58, 13000);
    const std::vector<Owner> kiln{{12455 + 58, 150, "War Horse"}, {12455 + 58 + 150, 50, "More Spells"}};
    const room::Room unknown = room::tally(t, owners(kiln), kUnknown, std::nullopt);
    check(!unknown.game, "the game's own is not known then");
    same(room::line(unknown),
          "creature room: 12,712 of 13,000 places for templates used, 288 left, mods through Kiln use 200 (War Horse 150, More Spells 50). "
          "Another loader changed the game's data and kept no record, so what it added cannot be told apart from the game's own",
          "nothing that is not measured");
    same(room::line(room::tally(table(100, 13000), owners({}), kUnknown, std::nullopt)),
          "creature room: 100 of 13,000 places for templates used, 12,900 left, no mod through Kiln adds any. Another loader changed the "
          "game's data and kept no record, so what it added cannot be told apart from the game's own",
          "no Kiln mod either");
    const room::Room remembered = room::tally(t, owners(kiln), kUnknown, 12454);
    check(remembered.game && *remembered.game == 12454, "the count an earlier clean start of this build measured");
    same(room::line(remembered),
          "creature room: mods use 258 of the 546 templates the game leaves free (War Horse 150, other loaders 58, More Spells 50); 288 left",
          "the rest is the other loader's");
    check(remembered.loaders() == 58, "... and counted as a loader's");
    const room::Room fewer = room::tally(table(12400, 13000), owners({}), kUnknown, 12454);
    check(!fewer.game, "fewer templates than the game's own: the remembered count is not this data's");
    // nothing says a loader wrote anything (no proof either): the rest are the game's own, unless a clean start counted fewer
    check(room::tally(t, owners(kiln), Record::Nothing, std::nullopt).game == std::optional<uint64_t>(12512), "nothing says otherwise");
    const room::Room left_over = room::tally(t, owners(kiln), Record::Nothing, 12454);
    check(left_over.game == std::optional<uint64_t>(12454) && left_over.loaders() == 58, "more than a clean start counted: a loader's");
    check(room::tally(table(12400, 13000), owners({}), Record::Nothing, 12454).game == std::optional<uint64_t>(12400),
          "fewer than remembered: what is here is the game's own");
    // a journal is measured: the remembered count does not override it
    check(room::tally(t, owners(kiln), kJournal, 12454).game == std::optional<uint64_t>(12512), "a journal's count");
}

void warnings() {
    auto at = [](uint32_t added) { return room::tally(table(12454 + added, 13000), owners({{12455, added, "War Horse"}}), kJournal, std::nullopt); };
    // 546 free: under 10 % is under 54.6 left
    check(!room::low(at(491)), "55 left of 546: no warning");
    check(room::low(at(492)), "54 left of 546: warning");
    same(room::warning(at(492)),
          "creature room: almost full: 54 templates left of the 546 the game leaves free; most used by War Horse 492. A template that does "
          "not fit is refused",
          "the warning names the largest contributors");
    check(room::low(at(546)) && at(546).left() == 0, "full");
    same(room::warning(room::tally(table(12990, 13000), owners({{1, 20, "War Horse"}}), kUnknown, std::nullopt)),
          "creature room: almost full: 10 templates left of 13,000 places; most used by War Horse 20. A template that does not fit is "
          "refused",
          "without the game's own, only what is measured");
    // Without the game's own, the free room is at least what is left plus what Kiln's mods use: a share under a tenth of
    // that is under a tenth of the real room too.
    check(room::low(room::tally(table(12990, 13000), owners({{1, 500, "War Horse"}}), kUnknown, std::nullopt)), "10 of at least 510");
    check(!room::low(room::tally(table(12990, 13000), owners({{1, 20, "War Horse"}}), kUnknown, std::nullopt)), "10 of at least 30");
    // the table's own size, never 13,000
    check(!room::low(room::tally(table(12454, 20000), owners({}), kJournal, std::nullopt)), "a larger table");
}

void refusal() {
    const room::Room r = room::tally(table(12454 + 312, 13000), owners(example()), kJournal, std::nullopt);
    same(room::users(r), "; used by War Horse 190, More Spells 80, Bears 20, Ants 12, Crows 6, Doors 4", "the refusal says how many each mod uses");
    same(room::users(room::tally(table(12, 13000), owners({}), kJournal, std::nullopt)), "", "nobody: nothing added to the refusal");
    std::vector<Owner> many;
    static const char* const names[] = {"m00", "m01", "m02", "m03", "m04", "m05", "m06", "m07", "m08", "m09", "m10", "m11", "m12", "m13"};
    for (uint32_t i = 0; i < 14; ++i) many.push_back({1 + i * 20, 20 - i, names[i]});
    const std::string s = room::users(room::tally(table(280, 13000), owners(many), kJournal, std::nullopt));
    check(s.find("m00 20") != std::string::npos && s.find("m11 9") != std::string::npos && s.find("m12") == std::string::npos &&
              s.find("2 others 15") != std::string::npos,
          "a long list ends in the others: " + s);
}

// Both tables: War Horse's creatures with bodies of their own take about 8 action sequences for each template.
room::Room sequences(std::vector<Owner> list, uint32_t added, Record record = kJournal) {
    return room::tally(ids(2170 + added, 8192), id_owners(list), record, std::nullopt);
}
void both() {
    const room::Room t = room::tally(table(12454 + 312, 13000), owners(example()), kJournal, std::nullopt);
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
    const room::Room t2 = room::tally(table(12454 + 500, 13000), owners({{12455, 500, "Deco"}}), kJournal, std::nullopt);
    const room::Room s2 = sequences({{2171, 100, "Deco"}}, 100);
    same(room::line(t2, &s2),
          "creature room: mods use 500 of the 546 templates and 100 of the 1,926 action sequences the game leaves free (templates / "
          "action sequences: Deco 500 / 100); 46 templates and 1,826 action sequences left; templates run out first",
          "templates run out first");
    const room::Room t0 = room::tally(table(12454, 13000), owners({}), kJournal, std::nullopt);
    const room::Room s0 = sequences({}, 0);
    same(room::line(t0, &s0),
          "creature room: mods use 0 of the 546 templates and 0 of the 1,926 action sequences the game leaves free; 546 templates and "
          "1,926 action sequences left",
          "nothing added: nothing runs out first");
    // one table known, the other not (no clean start measured the sequences yet)
    const room::Room u = sequences({}, 40, kUnknown);
    same(room::line(t0, &u),
          "creature room: mods use 0 of the 546 templates the game leaves free; 546 left; 2,210 of 4,096 places for action sequences "
          "used, 1,886 left, no mod through Kiln adds any. Another loader changed the game's data and kept no record, so what it added "
          "cannot be told apart from the game's own",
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
    const room::Room t = room::tally(table(12454 + 270, 13000), owners({{12455, 190, "War Horse"}, {12645, 80, "More Spells"}}), kJournal, std::nullopt);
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
    auto at = [](uint32_t added) { return room::tally(table(12454 + added, 13000), owners({{12455, added, "War Horse"}}), kJournal, std::nullopt); };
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

void remembering() {
    check(!room::remembered("", "aa"), "nothing stored");
    check(!room::remembered("not json", "aa"), "a broken file is no count");
    check(!room::remembered("{\"format\":1,\"game\":{\"aa\":\"12\"}}", "aa"), "not a number");
    const std::string one = room::remember("", "aa", 12460);
    check(room::remembered(one, "aa") == std::optional<uint64_t>(12460) && !room::remembered(one, "bb"), "kept per build");
    const std::string lower = room::remember(one, "aa", 12454);
    check(room::remembered(lower, "aa") == std::optional<uint64_t>(12454), "a cleaner start's smaller count replaces it");
    same(room::remember(lower, "aa", 12500), "", "a larger one does not (data with something unrecorded in it): nothing to write");
    check(room::remembered(room::remember(lower, "bb", 7), "aa") == std::optional<uint64_t>(12454), "another build's is added beside it");
}

void budget() {
    const room::Room r = room::tally(table(12454 + 250, 13000), owners({{12455, 200, "War Horse"}, {12655, 50, "other loaders", true}}), kJournal, std::nullopt);
    const room::Counts c = room::counts(r);
    check(c.known && c.capacity == 13000 && c.game == 12454 && c.mods == 200 && c.loaders == 50, "the budget's four numbers");
    check(c.capacity - c.game - c.mods - c.loaders == 296, "what is free is what is left");
    check(!room::counts(room::tally(table(100, 13000), owners({}), kUnknown, std::nullopt)).known, "not known: never reported as free");
}

}  // namespace

int main() {
    reading();
    counting();
    both();
    reporting();
    unrecorded();
    warnings();
    refusal();
    saying();
    remembering();
    budget();
    if (g_failed) {
        std::printf("creature-room-test: %d FAILED\n", g_failed);
        return 1;
    }
    std::printf("creature-room-test: ok\n");
    return 0;
}
