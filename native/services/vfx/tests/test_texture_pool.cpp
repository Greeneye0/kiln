// SPDX-License-Identifier: MIT
// The effect texture pool's sizes and words (texture_pool.h), against made-up mod lists. No game.
//   run_texture_pool.sh                          checks the lines Kiln Doctor reads against effect_texture_warnings.txt
//   run_texture_pool.sh --write-warnings <file>  writes them (crates/kiln-manage's test reads the same file)
#include <atomic>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

#include "../texture_pool.h"

namespace tp = kvx::texpool;

namespace {

int g_failed = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    g_failed += !ok;
}
void same(const std::string& got, const std::string& want, const char* what) {
    check(got == want, what);
    if (got != want) std::printf("     got:  %s\n     want: %s\n", got.c_str(), want.c_str());
}

constexpr uint64_t MiB = tp::kMiB;
// BC7, a full chain: 16 bytes a 4x4 block; `ranges`: the levels with more than 4 KiB left to the end of the chain.
tp::Texture tex(const char* mod, const char* id, uint32_t side, uint32_t block = 16) {
    tp::Texture t;
    t.mod = mod, t.id = id, t.width = t.height = side, t.block_bytes = block;
    uint64_t total = 0;
    std::vector<uint64_t> sizes;
    for (uint32_t s = side;; s /= 2) {
        const uint64_t blocks = uint64_t{(s + 3) / 4} * ((s + 3) / 4);
        sizes.push_back(blocks * block);
        total += sizes.back();
        t.levels++;
        if (s == 1) break;
    }
    uint64_t cum = 0;
    for (const uint64_t s : sizes) {
        if (total - cum > 4096) t.ranges++;
        cum += s;
    }
    return t;
}

void sizes() {
    // 1024x1024 BC7: 1,398,128 bytes of levels -> 22 pages of 64 KiB
    const tp::Texture big = tex("More Spells", "a", 1024);
    check(big.levels == 11 && tp::texture_bytes(big, 0) == 22 * tp::kPage, "a 1024x1024 chain is rounded up to 64 KiB pages");
    check(tp::texture_bytes(big, 1) == 6 * tp::kPage, "a small card leaves the top level out: a quarter");
    const tp::Texture tiny = tex("More Spells", "t", 8);
    check(tiny.ranges == 0 && tp::texture_bytes(tiny, 1) == tp::kPage && tp::texture_bytes(tiny, 0) == tp::kPage,
          "a texture with no ranges loses no level and takes one page");
    const tp::Texture bc1 = tex("War Horse", "h", 1024, 8);
    check(tp::texture_bytes(bc1, 0) == 11 * tp::kPage, "8 byte blocks take half");
}

tp::Need two_mods(uint32_t skip) {
    std::vector<tp::Texture> t = {tex("GlimmerFX", "g1", 1024), tex("More Spells", "s1", 1024), tex("More Spells", "s2", 1024),
                                  tex("More Spells", "s3", 512),
                                  tex("GlimmerFX", "s1", 1024)};  // the same texture named again: it counts once
    return tp::sum(t, skip);
}

void sums() {
    const tp::Need n = two_mods(0);
    // 22 + 22 + 22 + 6 pages
    check(n.textures == 4 && n.bytes == 72 * tp::kPage, "every texture once, whoever names it");
    check(n.mods.size() == 2 && n.mods[0].mod == "More Spells" && n.mods[0].bytes == 50 * tp::kPage && n.mods[0].textures == 3 &&
              n.mods[1].mod == "GlimmerFX" && n.mods[1].bytes == 22 * tp::kPage && n.mods[1].textures == 1,
          "by mod, the largest first");
    check(two_mods(1).bytes == (6 + 6 + 6 + 2) * tp::kPage, "with the skipped level");
    check(tp::sum({}, 0).textures == 0 && tp::sum({}, 0).bytes == 0, "no textures: nothing");
}

void bounds() {
    check(tp::most_added(8192 * MiB, 0) == 512 * MiB, "8 GB: a sixteenth");
    check(tp::most_added(24576 * MiB, 0) == 1024 * MiB, "never more than 1 GiB");
    check(tp::most_added(4096 * MiB, 1) == 128 * MiB, "4 GB, where the game leaves levels out: a thirty-second");
    check(tp::most_added(2048 * MiB, 1) == 64 * MiB, "2 GB: 64 MiB");
    check(tp::most_added(0, 0) == 256 * MiB && tp::most_added(0, 1) == 32 * MiB, "graphics memory not known: the small share of each tier");
}

tp::Need need_of(uint64_t mib, uint32_t textures, const char* mod = "More Spells") {
    tp::Need n;
    n.bytes = mib * MiB, n.textures = textures;
    if (textures) n.mods.push_back({mod, mib * MiB, textures});
    return n;
}

void plans() {
    const tp::Game big{256 * MiB, 0, 512, 8192 * MiB}, small{80 * MiB, 1, 512, 4096 * MiB};
    const auto room = [](uint32_t) { return true; };
    {
        const tp::Plan p = tp::plan(big, need_of(127, 93), true, room);
        check(p.pool == (256 + 128 + 16) * MiB && p.slots == 512 + 128 && !p.short_bytes && p.fits(),
              "8 GB: the game's pool, at least 128 MiB for mods, the reserve; slots for them too, in steps of 64");
    }
    {
        const tp::Plan p = tp::plan(big, need_of(44, 30), true, room);
        check(p.pool == (256 + 128 + 16) * MiB, "mods with little still get 128 MiB");
        check(tp::plan(small, need_of(5, 30), true, room).pool == (80 + 32 + 16) * MiB, "a quarter of it where the game leaves a level out");
        const tp::Plan q = tp::plan({256 * MiB, 0, 512, 1536 * MiB}, need_of(50, 30), true, room);
        check(q.pool == (256 + 96) * MiB && !q.short_bytes && q.fits(), "a card that cannot give the 128 MiB, but holds what the mods bring: not short");
    }
    {
        const tp::Plan p = tp::plan(small, need_of(32, 93), true, room);
        check(p.pool == (80 + 32 + 16) * MiB && !p.short_bytes && p.fits(), "4 GB: the same from 80 MiB");
    }
    {
        const tp::Plan p = tp::plan(small, need_of(200, 300), true, room);
        check(p.pool == (80 + 128) * MiB && p.short_bytes == 88 * MiB && !p.fits(), "4 GB with too much: the bound holds, what is short is known");
    }
    {
        const tp::Plan p = tp::plan({256 * MiB, 0, 512, 65536 * MiB}, need_of(4000, 93), true, room);
        check(p.pool == (256 + 1024) * MiB && p.short_bytes == (4000 + 16 - 1024) * MiB, "never more than 1 GiB on top");
    }
    {
        const tp::Plan p = tp::plan({2000 * MiB, 0, 512, 24576 * MiB}, need_of(400, 93), true, room);
        check(p.pool == tp::kPoolMax && p.short_bytes == (2000 + 416 - 2048) * MiB, "one allocation stays under 2 GiB");
    }
    {
        const tp::Plan p = tp::plan({4096 * MiB, 0, 512, 24576 * MiB}, need_of(100, 93), true, room);
        check(p.pool == 4096 * MiB, "a game pool that is already larger is left alone");
    }
    {
        const tp::Plan p = tp::plan(big, need_of(0, 0), false, room);
        check(!p.changes() && p.fits(), "no mod effects: the game's own values");
    }
    {
        const tp::Plan p = tp::plan(big, need_of(0, 0), true, room);
        check(p.pool == (256 + 16) * MiB && p.slots == 512 && p.fits(), "mod effects without textures: only the reserve");
    }
    {
        uint32_t asked = 0;
        const tp::Plan p = tp::plan(big, need_of(127, 93), true, [&](uint32_t n) { asked = n; return false; });
        check(asked == 640 + tp::kBindlessHeadroom && p.slots == 512 && p.pool == (256 + 144) * MiB && !p.fits(),
              "no bindless room for more slots: the game's 512, the pool still grows");
    }
    {
        const tp::Plan p = tp::plan(big, need_of(4000, 9000), true, room);
        check(p.slots == tp::kSlotMax, "at most 4096 slots");
    }
    {
        const tp::Plan p = tp::plan(big, need_of(127, 93), true, room);
        const std::vector<uint64_t> tries = tp::smaller_pools(p);
        check(tries == std::vector<uint64_t>{(256 + 72) * MiB, (256 + 16) * MiB, 256 * MiB},
              "a refused pool: half the addition, then the reserve alone, then the game's own");
        const tp::Plan half = tp::smaller(p, tries[0]), own = tp::smaller(p, tries[2]);
        check(half.refused == 400 * MiB && half.short_bytes == 71 * MiB && half.slots == 640 && !half.fits(), "the smaller plan knows what is short");
        check(own.slots == 512 && !own.changes() && own.short_bytes == 143 * MiB, "the last try is the game's values");
        check(tp::smaller(tp::plan(big, need_of(20, 30), true, room), (256 + 72) * MiB).fits(), "a smaller pool that still holds the mods' textures");
        check(tp::smaller_pools(tp::plan(big, need_of(0, 0), true, room)) == std::vector<uint64_t>{256 * MiB}, "only the reserve refused: the game's own");
    }
}

tp::Need named() {
    tp::Need n = need_of(127, 93);
    n.mods.push_back({"GlimmerFX", 119 * MiB, 77});
    n.bytes += 119 * MiB, n.textures += 77;
    return n;
}

void words() {
    const tp::Game big{256 * MiB, 0, 512, 8192 * MiB}, small{80 * MiB, 1, 512, 4096 * MiB};
    const auto room = [](uint32_t) { return true; };
    same(tp::boot_line(tp::plan(big, need_of(127, 93), true, room)),
         "effect textures: the game's 256 MiB and 127 MiB of mods (More Spells 127) in a pool of 400 MiB, 640 texture slots (the game's 512)",
         "the boot line");
    same(tp::boot_line(tp::plan(big, named(), true, room)),
         "effect textures: the game's 256 MiB and 246 MiB of mods (More Spells 127, GlimmerFX 119) in a pool of 518 MiB, 704 texture slots (the game's 512)",
         "the boot line with two mods");
    same(tp::boot_line(tp::plan(small, need_of(200, 300), true, room)),
         "effect textures: the game's 80 MiB and 200 MiB of mods (More Spells 200) in a pool of 208 MiB, 832 texture slots (the game's 512). "
         "4096 MiB of graphics memory allow 128 MiB more at most: 88 MiB do not fit, and some effects will be invisible",
         "the boot line of a card with too little");
    same(tp::boot_line(tp::plan(big, need_of(0, 0), true, room)),
         "effect textures: the game's 256 MiB, mods bring none of their own, in a pool of 272 MiB, 512 texture slots",
         "the boot line without mod textures");
    const tp::Plan asked = tp::plan(big, need_of(127, 93), true, room);
    same(tp::boot_line(tp::smaller(asked, 256 * MiB)),
         "effect textures: the game could not make a pool of 400 MiB: it has its own 256 MiB, and the mods' 127 MiB (More Spells 127) share it. "
         "Some effects will be invisible",
         "the game refused every larger pool");
    same(tp::boot_line(tp::smaller(asked, 328 * MiB)),
         "effect textures: the game's 256 MiB and 127 MiB of mods (More Spells 127) in a pool of 328 MiB, 640 texture slots (the game's 512). "
         "The game could not make a pool of 400 MiB: 71 MiB do not fit, and some effects will be invisible",
         "a smaller pool after a refusal");
    same(tp::off_line(need_of(127, 93)),
         "effect textures: Kiln can't enlarge the game's pool on this game build, so the mods' 127 MiB (More Spells 127) share the game's own. "
         "Some effects may be invisible",
         "a build Kiln does not know");
}

void lines() {
    tp::Miss m;
    check(tp::parse_game_line("[graphics] Could not create texture 'smoke_fog_loop_v2_albedo_8x16'", &m) && !m.slot &&
              m.name == "smoke_fog_loop_v2_albedo_8x16",
          "the game's line for a full pool");
    check(tp::parse_game_line("[E 00:01:15,451] [graphics] Could not create texture 'kiln_more-spells_ring'\n", &m) && m.name == "kiln_more-spells_ring",
          "with the game's time and a line end");
    check(tp::parse_game_line("[texture_loader] Failed to create texture id '0f3a', out of (free list) memory!", &m) && m.slot && m.name.empty(),
          "the game's line for a full table");
    check(tp::parse_game_line("[texture_loader] Failed to create texture id '0f3a', out of (map) memory!", &m) && m.slot, "and for its map");
    check(!tp::parse_game_line("[graphics] Could not create texture!", &m), "another line of the game's is not one of them");
    check(!tp::parse_game_line("[vfx] too many vfx resources", &m) && !tp::parse_game_line("", &m), "nor others");
}

std::vector<std::string> warnings() {
    const tp::Need two = named();
    tp::Need four = two;
    four.mods.push_back({"War Horse", 40 * MiB, 20});
    four.mods.push_back({"Ants", 2 * MiB, 4});
    four.mods.push_back({"Bears", 1 * MiB, 2});
    return {
        tp::warning({false, "smoke_fog_loop_v2_albedo_8x16"}, two, 704),
        tp::warning({true, ""}, two, 512),
        tp::warning({false, "kiln_more-spells_ring"}, four, 704),
        tp::warning({false, "vfx_ribbon_soft"}, need_of(0, 0), 512),
    };
}

void words_of_the_warning() {
    const auto w = warnings();
    same(w[0],
         "effect textures: no room in the game's pool for 'smoke_fog_loop_v2_albedo_8x16': effects that use it are invisible. "
         "Most used by More Spells 127 MiB, GlimmerFX 119 MiB",
         "the warning names the texture and the mods that use the most");
    same(w[1],
         "effect textures: all 512 of the game's texture slots are in use: effects that need another texture are invisible. "
         "Most used by More Spells 93, GlimmerFX 77",
         "the warning for a full table counts textures");
    same(w[2],
         "effect textures: no room in the game's pool for 'kiln_more-spells_ring': effects that use it are invisible. "
         "Most used by More Spells 127 MiB, GlimmerFX 119 MiB, War Horse 40 MiB, Ants 2 MiB and 1 more",
         "four mods at most are named");
    same(w[3], "effect textures: no room in the game's pool for 'vfx_ribbon_soft': effects that use it are invisible",
         "no mod has textures of its own: nothing to blame");
    same(tp::warning({true, ""}, need_of(0, 0), 0),
         "effect textures: all of the game's texture slots are in use: effects that need another texture are invisible",
         "a build Kiln does not know: the count of slots is not said");
}

void once() {
    std::atomic<bool> said{false};
    tp::Miss m;
    check(!tp::first_miss("[graphics] Could not create texture!", said, &m) && !said, "another line of the game's leaves the warning unsaid");
    check(tp::first_miss("[graphics] Could not create texture 'one'", said, &m) && m.name == "one", "the first texture without room is answered");
    check(!tp::first_miss("[graphics] Could not create texture 'two'", said, &m) &&
              !tp::first_miss("[graphics] Could not create texture 'one'", said, &m) &&
              !tp::first_miss("[texture_loader] Failed to create texture id '0f3a', out of (free list) memory!", said, &m),
          "once a session: no later one is, whatever it names");
}

void doctor(const char* file) {
    std::string made;
    for (const auto& l : warnings()) made += l + "\n";
    std::ifstream in(file, std::ios::binary);
    const std::string have((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
    same(have, made, "the warnings Kiln Doctor reads are effect_texture_warnings.txt's");
}

}  // namespace

int main(int argc, char** argv) {
    if (argc == 3 && !std::strcmp(argv[1], "--write-warnings")) {
        std::ofstream out(argv[2], std::ios::binary);
        for (const auto& l : warnings()) out << l << "\n";
        return out ? 0 : 1;
    }
    sizes();
    sums();
    bounds();
    plans();
    words();
    lines();
    words_of_the_warning();
    once();
    doctor(argc > 1 ? argv[1] : "");
    std::printf("texture-pool-test: %s\n", g_failed ? "FAILED" : "all passed");
    return g_failed ? 1 : 0;
}
