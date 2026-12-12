// SPDX-License-Identifier: MIT
// The pure half of wiring load_world (src/menu_wire.h): sigdb constants into MenuLayout and the poster ids, and the checks
// on the four command posters against a fake piece of code. The numbers below are a fixture, not the game's.
#include <doctest.h>

#include <cstring>
#include <map>
#include <set>
#include <string>
#include <vector>

#include "menu_wire.h"

using namespace kiln::devbridge;

namespace {

// every layout constant of the fixture gets a distinct non-zero value
std::map<std::string, int64_t> fixture_constants() {
    std::map<std::string, int64_t> m;
    int64_t v = 0x100;
    for (size_t i = 0; i < kLayoutConstantCount; ++i) m[kLayoutConstants[i].name] = (v += 0x10);
    m["menu/cmd.select_character"] = 0x31;
    m["menu/cmd.select_world"] = 0x32;
    m["menu/cmd.session_area"] = 0x33;
    m["menu/cmd.start"] = 0x34;
    m["menu/cmd.delete_world"] = 0x3A;
    return m;
}

ConstantFn lookup(const std::map<std::string, int64_t>& m) {
    return [m](const std::string& name) -> std::optional<int64_t> {
        const auto it = m.find(name);
        if (it == m.end()) return std::nullopt;
        return it->second;
    };
}

// a fake poster: some code bytes, the command id inside, at a known place
struct FakeCode {
    std::vector<uint8_t> bytes = std::vector<uint8_t>(0x100, 0x90);
    uintptr_t base() const { return reinterpret_cast<uintptr_t>(bytes.data()); }
    ReadFn reader() const {
        return [this](uintptr_t a, void* out, size_t n) {
            if (a < base() || a + n > base() + bytes.size()) return false;  // unreadable
            std::memcpy(out, reinterpret_cast<const void*>(a), n);
            return true;
        };
    }
};

PosterSite site_of(const FakeCode& c, size_t at, uint8_t id) {
    PosterSite s;
    s.name = "PostThing";
    s.entry = c.base();
    s.id_site = c.base() + at;
    s.id = id;
    return s;
}

}  // namespace

TEST_CASE("menu_wire: the layout is filled from the constants, one field each") {
    const auto m = fixture_constants();
    MenuLayout l;
    REQUIRE(fill_menu_layout(lookup(m), &l).empty());
    CHECK(l.complete());
    // every constant landed in its own field: the fields hold the 25 distinct values
    std::set<uint32_t> seen;
    for (size_t i = 0; i < kLayoutConstantCount; ++i) {
        const uint32_t v = l.*(kLayoutConstants[i].field);
        CHECK(v == m.at(kLayoutConstants[i].name));
        seen.insert(v);
    }
    CHECK(seen.size() == kLayoutConstantCount);
    // and the table names every field of the layout: 25 of them
    CHECK(kLayoutConstantCount == 25);
}

TEST_CASE("menu_wire: a constant that is missing, zero or too big refuses the layout and leaves it alone") {
    for (size_t drop = 0; drop < kLayoutConstantCount; ++drop) {
        auto m = fixture_constants();
        const std::string name = kLayoutConstants[drop].name;
        MenuLayout l;
        l.mode = 7;  // a sentinel: a refused fill must not touch the layout
        m.erase(name);
        const std::string why = fill_menu_layout(lookup(m), &l);
        CHECK_MESSAGE(why.find(name) != std::string::npos, why);
        CHECK(l.mode == 7);
        CHECK(l.pregame_game_app == 0);
        m[name] = 0;
        CHECK(fill_menu_layout(lookup(m), &l).find(name) != std::string::npos);
        m[name] = -4;
        CHECK(fill_menu_layout(lookup(m), &l).find(name) != std::string::npos);
        m[name] = 0x100000000ll;
        CHECK(fill_menu_layout(lookup(m), &l).find(name) != std::string::npos);
    }
    MenuLayout l;
    CHECK_FALSE(fill_menu_layout(ConstantFn{}, &l).empty());  // no lookup at all
}

TEST_CASE("menu_wire: the poster ids come from the constants and must be usable") {
    auto m = fixture_constants();
    PosterIds ids;
    REQUIRE(fill_poster_ids(lookup(m), &ids).empty());
    CHECK(ids.select_character == 0x31);
    CHECK(ids.select_world == 0x32);
    CHECK(ids.session_area == 0x33);
    CHECK(ids.start == 0x34);
    CHECK(ids.delete_world == 0x3A);
    CHECK(poster_ids_problem(ids).empty());

    for (const char* gone : {"menu/cmd.select_character", "menu/cmd.select_world", "menu/cmd.session_area", "menu/cmd.start",
                             "menu/cmd.delete_world"}) {
        auto n = m;
        n.erase(gone);
        PosterIds x;
        const std::string why = fill_poster_ids(lookup(n), &x);
        CHECK_MESSAGE(why.find(gone) != std::string::npos, why);
        n[gone] = 256;  // not a byte
        CHECK_FALSE(fill_poster_ids(lookup(n), &x).empty());
    }
}

TEST_CASE("menu_wire: no poster may carry the delete command, none the same id as another, none zero") {
    PosterIds ids;
    REQUIRE(fill_poster_ids(lookup(fixture_constants()), &ids).empty());
    uint8_t* fields[] = {&ids.select_character, &ids.select_world, &ids.session_area, &ids.start};
    for (uint8_t* f : fields) {
        const PosterIds before = ids;
        *f = ids.delete_world;
        const std::string why = poster_ids_problem(ids);
        CHECK_MESSAGE(why.find("deletes a world") != std::string::npos, why);
        *f = 0;
        CHECK_FALSE(poster_ids_problem(ids).empty());
        ids = before;
    }
    ids.session_area = ids.select_world;
    CHECK(poster_ids_problem(ids).find("same id") != std::string::npos);
    ids = PosterIds{};
    CHECK_FALSE(poster_ids_problem(ids).empty());
}

TEST_CASE("menu_wire: a poster is checked at its live id byte") {
    FakeCode c;
    c.bytes[0x47] = 0x32;
    const PosterSite ok = site_of(c, 0x47, 0x32);
    CHECK(poster_problem(ok, 0x3A, c.reader()).empty());

    // the code writes another id than sigdb says: refused, with both ids named
    c.bytes[0x47] = 0x3A;
    const std::string why = poster_problem(ok, 0x3A, c.reader());
    CHECK(why.find("0x3a") != std::string::npos);
    CHECK(why.find("0x32") != std::string::npos);
    c.bytes[0x47] = 0x33;
    CHECK_FALSE(poster_problem(ok, 0x3A, c.reader()).empty());
    c.bytes[0x47] = 0x32;
    CHECK(poster_problem(ok, 0x3A, c.reader()).empty());  // and back: the check reads the live byte every time
}

TEST_CASE("menu_wire: a poster that is not what sigdb describes is refused") {
    FakeCode c;
    c.bytes[0x47] = 0x32;
    const ReadFn rd = c.reader();
    // the delete command is never an id to post, even when the code really writes it
    c.bytes[0x47] = 0x3A;
    CHECK(poster_problem(site_of(c, 0x47, 0x3A), 0x3A, rd).find("not one to post") != std::string::npos);
    c.bytes[0x47] = 0x32;
    CHECK(poster_problem(site_of(c, 0x47, 0), 0x3A, rd).find("not one to post") != std::string::npos);

    PosterSite s = site_of(c, 0x47, 0x32);
    s.entry = 0;
    CHECK_FALSE(poster_problem(s, 0x3A, rd).empty());
    s = site_of(c, 0x47, 0x32);
    s.id_site = 0;
    CHECK_FALSE(poster_problem(s, 0x3A, rd).empty());
    // the id byte before or at the entry, or far from it, is not inside the poster
    s = site_of(c, 0, 0x32);
    CHECK(poster_problem(s, 0x3A, rd).find("not inside") != std::string::npos);
    s = site_of(c, 0x47, 0x32);
    s.id_site = s.entry - 1;
    CHECK(poster_problem(s, 0x3A, rd).find("not inside") != std::string::npos);
    s = site_of(c, 0x47, 0x32);
    s.id_site = s.entry + kPosterBodyMax + 1;
    CHECK(poster_problem(s, 0x3A, rd).find("not inside") != std::string::npos);
    // unreadable memory: refused, never assumed
    FakeCode small;
    small.bytes.resize(0x10);
    s = site_of(c, 0x47, 0x32);
    CHECK(poster_problem(s, 0x3A, small.reader()).find("could not be read") != std::string::npos);
    CHECK_FALSE(poster_problem(s, 0x3A, ReadFn{}).empty());
}
