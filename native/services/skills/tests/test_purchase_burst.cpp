// SPDX-License-Identifier: MIT
// KR-G3ZC purchase burst: purchase_burst_logic.h's Patcher against a fake of the game's code (the 13-byte site of client
// 27410447 with its neighbours, the exe file's copy beside it) and a fake kiln.internal.hooks v2 (patch_code records
// the byte it replaced, unpatch_code puts it back whatever is there now, as kiln.hooks does), plus a model of what the
// burst draws: skills/TreePageDrawNode's page entry (the canvas-local position at +4/+8, the screen-space centre it
// stores at +0xc/+0x10) read through the live displacement bytes.
//
//   1. applied: the game's bytes go to the screen centre through two patches, the burst draws on the node, restore
//      puts the game's bytes back;
//   2. already patched by someone else (Flameborn Skills writes the same two bytes itself): nothing written, nothing
//      recorded, restore leaves them;
//   3. pattern mismatch: another offset, one byte fixed and not the other, another module's hook in the window, the
//      exe's own code reading other offsets, sigdb names that do not fit: refused, nothing written;
//   4. kiln.hooks refusing a patch: nothing stays written;
//   5. restore after another module changed a byte since: that byte stays, Kiln's other byte goes back;
//   6. no view of the exe file's code: the live pair alone decides.
//
// `--vanilla` runs only the burst model without Kiln (the game as shipped): the burst must miss the node, so the check
// fails (tests/purchase_burst_test.sh asserts that).
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "purchase_burst_logic.h"

using namespace kiln::skills::purchase_burst;

namespace {

int g_checks = 0, g_failed = 0;
bool g_vanilla_only = false;

void check(bool ok, const std::string& what) {
    ++g_checks;
    if (!ok) ++g_failed;
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what.c_str());
}

// The game's code around the burst on client 27410447 (skills/TreePageDrawNode +0x396, VA 0x140cce006): mov rax,[rbx+40h];
// lea rcx,[rbp-49h]; then the site at 0x140cce00e: movss xmm1,[rdi+4]; movaps xmm6,xmm0; movss xmm0,[rdi+8]; mov dl,4.
constexpr uintptr_t kBase = 0x140cce006;
const std::vector<uint8_t> kGame = {0x48, 0x8B, 0x43, 0x40, 0x48, 0x8D, 0x4D, 0xB7,                    // context
                                    0xF3, 0x0F, 0x10, 0x4F, 0x04, 0x0F, 0x28, 0xF0, 0xF3, 0x0F, 0x10, 0x47, 0x08,  // site
                                    0xB2, 0x04, 0xF3, 0x0F, 0x59, 0x35};                             // context
constexpr uintptr_t kSite = kBase + 8, kX = kSite + 4, kY = kSite + 12;

Site site() {
    Site s;
    s.start = kSite, s.x = kX, s.y = kY;
    s.from_x = 0x04, s.from_y = 0x08, s.to_x = 0x0C, s.to_y = 0x10;  // the sigdb captures on all five qualified clients
    return s;
}

// The game's code and kiln.hooks' patches over it.
struct FakeCode final : Code {
    std::vector<uint8_t> live_bytes = kGame, file_bytes = kGame;
    bool has_file = true, refuse_x = false, refuse_y = false;
    struct Patch {
        uintptr_t at;
        uint8_t replaced;
    };
    std::map<KilnHandle, Patch> patches;
    KilnHandle next = 1;
    int patch_calls = 0, unpatch_calls = 0;

    uint8_t& at(uintptr_t a) { return live_bytes.at(a - kBase); }
    bool in(uintptr_t a, size_t n) const { return a >= kBase && a + n <= kBase + live_bytes.size(); }
    bool live(uintptr_t a, uint8_t* out, size_t n) override {
        if (!in(a, n)) return false;
        std::memcpy(out, live_bytes.data() + (a - kBase), n);
        return true;
    }
    bool original(uintptr_t a, uint8_t* out, size_t n) override {
        if (!has_file || !in(a, n)) return false;
        std::memcpy(out, file_bytes.data() + (a - kBase), n);
        return true;
    }
    bool patch(uintptr_t a, uint8_t value, KilnHandle* out) override {
        ++patch_calls;
        if ((a == kX && refuse_x) || (a == kY && refuse_y) || !in(a, 1)) return false;
        *out = next++;
        patches[*out] = {a, at(a)};
        at(a) = value;
        return true;
    }
    bool unpatch(KilnHandle h) override {
        ++unpatch_calls;
        auto it = patches.find(h);
        if (it == patches.end()) return false;
        at(it->second.at) = it->second.replaced;  // kiln.hooks' unpatch: the replaced byte, whatever is there now
        patches.erase(it);
        return true;
    }
    bool unchanged() const { return live_bytes == kGame; }
};

// skills/TreePageDrawNode's page entry as it is when the burst draws: the canvas-local position (pos * zoom) at +4/+8,
// then the node widget's laid-out rectangle centre (screen space: the canvas' origin and pan + the widget's place) at
// +0xc/+0x10. The burst reads two floats of it through the live displacement bytes.
struct Burst {
    float x, y;
};
Burst burst(FakeCode& code, float canvas_x, float canvas_y, float screen_x, float screen_y) {
    uint8_t entry[0x50] = {};
    std::memcpy(entry + 0x04, &canvas_x, 4);
    std::memcpy(entry + 0x08, &canvas_y, 4);
    std::memcpy(entry + 0x0C, &screen_x, 4);
    std::memcpy(entry + 0x10, &screen_y, 4);
    Burst b{};
    std::memcpy(&b.x, entry + code.at(kX), 4);
    std::memcpy(&b.y, entry + code.at(kY), 4);
    return b;
}

// A node at canvas (1200, 640) * zoom 0.75 on a canvas whose content starts at (310, 140) on screen, panned by (-420, -90).
bool on_node(FakeCode& code) {
    const float cx = 1200.0f * 0.75f, cy = 640.0f * 0.75f;
    const float sx = 310.0f - 420.0f + cx, sy = 140.0f - 90.0f + cy;
    const Burst b = burst(code, cx, cy, sx, sy);
    return std::fabs(b.x - sx) < 0.01f && std::fabs(b.y - sy) < 0.01f;
}

void test_vanilla() {
    FakeCode code;
    check(on_node(code), "vanilla: the game's burst draws on the node it was bought on");
}

void test_applied() {
    FakeCode code;
    Patcher p;
    const Outcome o = p.apply(code, site());
    check(o.result == Result::Applied && o.file_checked, "applied: the game's bytes, checked against the file: " + o.why);
    check(code.at(kX) == 0x0C && code.at(kY) == 0x10, "applied: the reads are [rdi+0xc] / [rdi+0x10]");
    check(code.patches.size() == 2 && code.patch_calls == 2, "applied: two kiln.hooks patches, one byte each");
    std::vector<uint8_t> rest = code.live_bytes;
    rest[kX - kBase] = kGame[kX - kBase], rest[kY - kBase] = kGame[kY - kBase];
    check(rest == kGame, "applied: no other byte changed");
    check(on_node(code), "applied: the burst draws on the node bought");
    check(p.patched(), "applied: Kiln holds its two patches");
    const Outcome again = p.apply(code, site());
    check(again.result == Result::Applied && code.patch_calls == 2, "applied: a second apply writes nothing");
    const Restored r = p.restore(code);
    check(r.restored == 2 && r.left == 0 && code.unchanged() && code.patches.empty(),
          "applied: restore puts the game's bytes back through unpatch_code");
    check(!p.patched() && p.restore(code).restored == 0, "applied: a second restore does nothing");
}

void test_flameborn_first() {
    FakeCode code;
    code.at(kX) = 0x0C, code.at(kY) = 0x10;  // Flameborn Skills' own patch, written directly (not through kiln.hooks)
    Patcher p;
    const Outcome o = p.apply(code, site());
    check(o.result == Result::AlreadyApplied, "already patched by someone else: left as it is: " + o.why);
    check(code.patch_calls == 0 && code.patches.empty(), "already patched: nothing written, nothing recorded");
    check(!p.patched(), "already patched: Kiln holds no patch");
    check(on_node(code), "already patched: the burst draws on the node");
    const Restored r = p.restore(code);
    check(r.restored == 0 && r.left == 0 && code.at(kX) == 0x0C && code.at(kY) == 0x10 && code.unpatch_calls == 0,
          "already patched: restore never undoes the other module's fix");
    // the same without the exe file's view
    FakeCode blind;
    blind.has_file = false;
    blind.at(kX) = 0x0C, blind.at(kY) = 0x10;
    Patcher q;
    check(q.apply(blind, site()).result == Result::AlreadyApplied && blind.patch_calls == 0,
          "already patched, no file view: left as it is");
}

void refused(const char* what, Result want, FakeCode& code, const Site& s) {
    const std::vector<uint8_t> before = code.live_bytes;
    Patcher p;
    const Outcome o = p.apply(code, s);
    check(o.result == want, std::string("pattern mismatch (") + what + "): " + result_name(o.result) + ": " + o.why);
    check(code.patch_calls == 0 && code.live_bytes == before && !p.patched(),
          std::string("pattern mismatch (") + what + "): nothing written");
}

void test_mismatch() {
    {
        FakeCode code;
        code.at(kX) = 0x14, code.at(kY) = 0x18;
        refused("another offset", Result::Conflict, code, site());
    }
    {
        FakeCode code;
        code.at(kX) = 0x0C;  // x fixed, y not
        refused("only x fixed", Result::Conflict, code, site());
    }
    {
        FakeCode code;
        code.at(kY) = 0x10;  // y fixed, x not
        refused("only y fixed", Result::Conflict, code, site());
    }
    {
        FakeCode code;  // another module's 5-byte jump over the first read
        code.at(kSite) = 0xE9, code.at(kSite + 1) = 0x11, code.at(kSite + 2) = 0x22, code.at(kSite + 3) = 0x33;
        refused("a hook in the window", Result::Conflict, code, site());
    }
    {
        FakeCode code;  // the movaps between the reads changed
        code.at(kSite + 7) = 0xF1;
        refused("a byte between the reads", Result::Conflict, code, site());
    }
    {
        FakeCode code;  // an exe whose own burst reads other offsets (the same bytes live)
        code.file_bytes[kX - kBase] = 0x24, code.file_bytes[kY - kBase] = 0x28;
        code.live_bytes = code.file_bytes;
        refused("the exe's own reads differ", Result::Refused, code, site());
    }
    {
        FakeCode code;
        Site s = site();
        s.to_x = s.from_x;
        refused("from == to", Result::Refused, code, s);
        Site t = site();
        t.x = kY, t.y = kX;
        refused("x after y", Result::Refused, code, t);
        Site u = site();
        u.from_y = 0x80;
        refused("not a positive disp8", Result::Refused, code, u);
    }
}

void test_kiln_hooks_refuses() {
    {
        FakeCode code;
        code.refuse_x = true;
        Patcher p;
        const Outcome o = p.apply(code, site());
        check(o.result == Result::Failed && code.unchanged() && !p.patched(),
              "kiln.hooks refuses the x patch: failed, nothing written: " + o.why);
    }
    {
        FakeCode code;
        code.refuse_y = true;
        Patcher p;
        const Outcome o = p.apply(code, site());
        check(o.result == Result::Failed && code.unchanged() && code.patches.empty() && code.unpatch_calls == 1 && !p.patched(),
              "kiln.hooks refuses the y patch: the x patch goes back, nothing stays written: " + o.why);
    }
}

void test_restore_after_change() {
    FakeCode code;
    Patcher p;
    check(p.apply(code, site()).result == Result::Applied, "changed since: applied first");
    code.at(kX) = 0x20;  // another module writes the x read after Kiln
    const Restored r = p.restore(code);
    check(r.restored == 1 && r.left == 1, "changed since: one byte back, one left");
    check(code.at(kX) == 0x20 && code.at(kY) == 0x08, "changed since: the other module's byte stays, Kiln's y goes back");
}

void test_no_file_view() {
    FakeCode code;
    code.has_file = false;
    Patcher p;
    const Outcome o = p.apply(code, site());
    check(o.result == Result::Applied && !o.file_checked && on_node(code),
          "no file view: the live game's pair is patched (the window was matched by sigdb's resolve): " + o.why);
    FakeCode other;
    other.has_file = false;
    other.at(kX) = 0x14;
    refused("no file view, another offset", Result::Conflict, other, site());
}

}  // namespace

int main(int argc, char** argv) {
    for (int i = 1; i < argc; ++i)
        if (std::strcmp(argv[i], "--vanilla") == 0) g_vanilla_only = true;
    if (g_vanilla_only) {
        test_vanilla();
    } else {
        test_applied();
        test_flameborn_first();
        test_mismatch();
        test_kiln_hooks_refuses();
        test_restore_after_change();
        test_no_file_view();
    }
    if (g_failed) {
        std::printf("FAIL test_purchase_burst%s: %d of %d checks failed\n", g_vanilla_only ? " --vanilla" : "", g_failed,
                    g_checks);
        return 1;
    }
    std::printf("PASS test_purchase_burst (%d checks)\n", g_checks);
    return 0;
}
