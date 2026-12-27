// SPDX-License-Identifier: MIT
#include "../../owner_retire.h"
// Host tests for kiln.visuals body shapes (body_scale_core.h): the published table, owner rows and refusals, the drawn
// scale, label copies and passes, and lock-free reads against a writer (run under ASan/UBSan and TSan).
#include <algorithm>
#include <atomic>
#include <bit>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <thread>
#include <vector>

#include "body_scale_core.h"

namespace {
int g_fail = 0;
void check(bool ok, const char* what) {
    if (!ok) {
        std::fprintf(stderr, "FAIL: %s\n", what);
        ++g_fail;
    }
}

KilnVisualsBodyShape row(uint32_t e, float h, float w = 1.f, float l = 1.f) { return KilnVisualsBodyShape{e, h, w, l}; }

bool has(const kbody::Table& t, uint32_t e, float h, float w, float l) {
    kbody::Factors f;
    return t.find(e, &f) && f.height == h && f.width == w && f.labels == l;
}

void table_basics() {
    kbody::Table t;
    kbody::Factors f;
    check(!t.find(5, &f) && t.live() == 0 && t.version() == 0, "an empty table finds nothing");
    check(!t.may_hold(5) && !t.may_hold(2000), "an empty table holds nobody (the draw stage looks nothing up)");
    check(t.publish({{5, {1.2f, 1.1f, 1.3f}}}), "publish a player's row");
    check(t.may_hold(5) && t.may_hold(6) && !t.may_hold(0), "a player id is looked up, entity 0 never");
    check(!t.may_hold(2000) && !t.may_hold(kbody::kMaxPlayerEntity + 1),
          "with only players' rows a non-player id is skipped without a lookup");
    check(t.publish({{5, {1.2f, 1.1f, 1.3f}}, {2000, {0.5f, 0.5f, 0.5f}}}), "publish two rows");
    check(has(t, 5, 1.2f, 1.1f, 1.3f) && has(t, 2000, 0.5f, 0.5f, 0.5f), "both rows are found");
    check(t.may_hold(2000) && t.may_hold(3000), "with a non-player row every id is looked up");
    check(!t.find(6, &f) && !t.find(0, &f), "other entities and 0 are not");
    check(t.live() == 2 && t.nonplayer() == 1 && t.version() == 2, "live, non-player count and version");
    check(!t.publish({{0, {}}}), "entity 0 is refused");
    std::vector<kbody::Table::Entry> big(kbody::kMaxRows + 1);
    for (uint32_t i = 0; i < big.size(); ++i) big[i] = {i + 1, {2.f, 2.f, 2.f}};
    check(!t.publish(big), "more than kMaxRows is refused");
    check(t.version() == 2 && has(t, 5, 1.2f, 1.1f, 1.3f), "a refused publish changes nothing");
    big.pop_back();
    check(t.publish(big) && t.live() == kbody::kMaxRows, "kMaxRows rows fit");
    bool all = true;
    for (uint32_t i = 1; i <= kbody::kMaxRows; ++i) all = all && has(t, i, 2.f, 2.f, 2.f);
    check(all, "every one of kMaxRows rows is found (probe chains at half load)");
    check(!t.find(5000, &f), "a missing entity at half load ends its probe");
    check(t.publish({}) && t.live() == 0 && !t.find(5, &f), "an empty publish clears");
}

void owners_rules() {
    kbody::Table t;
    kbody::Owners o(t);
    const KilnOwner a = 11, b = 22;
    KilnVisualsBodyShape r[3] = {row(5, 1.2f), row(6, 1.f, 0.8f), row(7, 1.f, 1.f, 1.5f)};
    check(o.apply(0, r, 1, sizeof r[0], 0) == KILN_ERR_INVALID_ARGUMENT, "owner 0 is refused");
    check(o.apply(a, nullptr, 1, sizeof r[0], 0) == KILN_ERR_INVALID_ARGUMENT, "rows NULL with count is refused");
    check(o.apply(a, r, 1, sizeof r[0] - 1, 0) == KILN_ERR_INVALID_ARGUMENT, "a short row_size is refused");
    check(o.apply(a, r, 1, sizeof r[0], 2u) == KILN_ERR_INVALID_ARGUMENT, "unknown flag bits are refused");
    const float bad[] = {0.f, -1.f, std::numeric_limits<float>::quiet_NaN(), std::numeric_limits<float>::infinity()};
    for (float v : bad) {
        KilnVisualsBodyShape x[2] = {row(5, 1.2f), row(9, 1.f, 1.f, 1.f)};
        x[1].height = v;
        check(o.apply(a, x, 2, sizeof x[0], 0) == KILN_ERR_INVALID_ARGUMENT, "a factor that is not finite and > 0 is refused");
        x[1].height = 1.f;
        x[1].width = v;
        check(o.apply(a, x, 2, sizeof x[0], 0) == KILN_ERR_INVALID_ARGUMENT, "a bad width is refused");
        x[1].width = 1.f;
        x[1].labels = v;
        check(o.apply(a, x, 2, sizeof x[0], 0) == KILN_ERR_INVALID_ARGUMENT, "bad labels are refused");
    }
    KilnVisualsBodyShape zero = row(0, 1.2f);
    check(o.apply(a, &zero, 1, sizeof zero, 0) == KILN_ERR_INVALID_ARGUMENT, "entity 0 is refused");
    check(t.version() == 0 && t.live() == 0, "refused calls publish nothing (all or nothing)");

    check(o.apply(a, r, 3, sizeof r[0], 0) == KILN_OK && t.live() == 3, "three rows");
    check(has(t, 5, 1.2f, 1.f, 1.f) && has(t, 6, 1.f, 0.8f, 1.f) && has(t, 7, 1.f, 1.f, 1.5f), "the rows as given");
    KilnVisualsBodyShape back = row(6, 1.f);
    check(o.apply(a, &back, 1, sizeof back, 0) == KILN_OK && t.live() == 2 && !has(t, 6, 1.f, 0.8f, 1.f),
          "an all-1 row removes the entity's row");

    // A wider stride: the caller's rows may be larger than this header's record.
    struct Wide {
        KilnVisualsBodyShape r;
        uint32_t extra[3];
    } w[2] = {{row(30, 2.f), {7, 7, 7}}, {row(31, 3.f), {7, 7, 7}}};
    check(o.apply(b, &w[0].r, 2, sizeof(Wide), 0) == KILN_OK && has(t, 30, 2.f, 1.f, 1.f) && has(t, 31, 3.f, 1.f, 1.f),
          "row_size larger than the record steps by row_size");

    // The newest row of any owner wins; dropping it shows the older owner's again.
    KilnVisualsBodyShape mine = row(5, 0.7f);
    check(o.apply(b, &mine, 1, sizeof mine, 0) == KILN_OK && has(t, 5, 0.7f, 1.f, 1.f), "the newer owner's row wins");
    o.clear_owner(b);
    kiln::retire::mark(987654);
    check(o.apply(987654, &mine, 1, sizeof mine, 0) == KILN_ERR_REVOKED, "retired owner cannot reapply");
    check(has(t, 5, 1.2f, 1.f, 1.f) && !has(t, 30, 2.f, 1.f, 1.f), "clear_owner shows the older owner's row again");
    KilnVisualsBodyShape again = row(5, 1.4f);
    check(o.apply(a, &again, 1, sizeof again, 0) == KILN_OK && has(t, 5, 1.4f, 1.f, 1.f), "an owner replaces its own row");

    // REPLACE drops the owner's other rows; count 0 with it clears the owner.
    KilnVisualsBodyShape only = row(8, 1.1f);
    check(o.apply(a, &only, 1, sizeof only, KILN_VISUALS_BODY_REPLACE) == KILN_OK && t.live() == 1 && has(t, 8, 1.1f, 1.f, 1.f),
          "REPLACE keeps only the new rows");
    check(o.apply(a, nullptr, 0, 0, KILN_VISUALS_BODY_REPLACE) == KILN_OK && t.live() == 0 && o.rows(a) == 0,
          "REPLACE with no rows clears the owner");
    check(o.apply(a, nullptr, 0, 0, 0) == KILN_OK, "an empty call without REPLACE is fine");

    // Capacity across owners: the union must fit; a call that overflows it is undone.
    std::vector<KilnVisualsBodyShape> many(kbody::kMaxRows);
    for (uint32_t i = 0; i < many.size(); ++i) many[i] = row(i + 1, 1.5f);
    check(o.apply(a, many.data(), static_cast<uint32_t>(many.size()), sizeof many[0], 0) == KILN_OK &&
              t.live() == kbody::kMaxRows,
          "kMaxRows entities fit");
    const uint64_t v = t.version();
    KilnVisualsBodyShape extra = row(5000, 2.f);
    check(o.apply(b, &extra, 1, sizeof extra, 0) == KILN_ERR_INVALID_ARGUMENT && o.rows(b) == 0 && t.version() == v,
          "one entity over the table is refused and undone");
    KilnVisualsBodyShape same = row(3, 2.f);
    check(o.apply(b, &same, 1, sizeof same, 0) == KILN_OK && has(t, 3, 2.f, 1.f, 1.f),
          "another owner's row for an entity already in the table fits");
    o.clear_all();
    check(t.live() == 0, "clear_all");
}

// The game's two readers of a RenderTransform scale, written out from the RE here, apart from body_scale_core.h
// (docs/re/character-editor-body.md 3.1, C 27410447):
//  - the drawn model: the render scene's GPU upload packs ONE float scale into keen::RenderInstanceData (+0xc): when the
//    three axes agree within 0.1 % (at least 0.001; the test at 0xf9d960) their largest, else the largest magnitude
//    (0x117856..0x11790c);
//  - the slot matrices held items hang on: body/RenderTransformMatrix (0xfa29b0) multiplies the orientation's rows by
//    x, y and z apiece (update_animation_graph_slots_2).
float model_scale(const float s[3]) {
    const float hi = std::max({s[0], s[1], s[2]}), lo = std::min({s[0], s[1], s[2]});
    const float tol = std::max(std::max(std::fabs(hi), std::fabs(lo)) * 0.001f, 0.001f);
    if (tol >= std::fabs(lo - hi)) return hi;
    return std::max({std::fabs(s[0]), std::fabs(s[1]), std::fabs(s[2])});
}
// The body and every slot attachment agree when each slot axis is the model's one scale.
bool body_and_hands_agree(const float s[3]) {
    const float m = model_scale(s);
    return s[0] == m && s[1] == m && s[2] == m;
}

void drawn() {
    float out[3];
    // requiredfield's report (0.2.0-dev.33.19): Height 0.8, Width 1.048 on a body at the game's scale. The old stage wrote
    // (1.048, 0.8, 1.048): the model drew at 1.048 (no visible change) and the sword hung at a 0.8-high hand.
    const float one[3] = {1.f, 1.f, 1.f};
    kbody::drawn_scale(one, kbody::Factors{0.8f, 1.048f, 0.8f}, out);
    check(body_and_hands_agree(out), "an uneven shape: the drawn body and the held items' slots take one scale");
    check(model_scale(out) == 0.8f, "...the height: the body is drawn 0.8 tall (the width is not in this scale)");
    check(kbody::width_differs(kbody::Factors{0.8f, 1.048f, 0.8f}) && !kbody::width_differs(kbody::Factors{0.8f, 0.8f, 1.f}),
          "a width other than the height is the one that needs body proportions");
    // BodyShape.Uniform(0.8) drew right on 33.19 (requiredfield) and still does.
    kbody::drawn_scale(one, kbody::Factors{0.8f, 0.8f, 0.8f}, out);
    check(body_and_hands_agree(out) && out[1] == 0.8f, "a uniform shape draws at its factor");
    // A shape on an entity the game (or World.SetTransformScale) scales: what the game would draw, times the height.
    const float big[3] = {1.25f, 1.25f, 1.25f};
    kbody::drawn_scale(big, kbody::Factors{0.8f, 1.f, 1.f}, out);
    check(body_and_hands_agree(out) && out[0] == 1.f, "the game's scale times the height");
    kbody::drawn_scale(big, kbody::Factors{std::numeric_limits<float>::max(), 1.f, 1.f}, out);
    check(std::equal(big, big + 3, out), "a height product that overflows leaves the transform intact");
    const float uneven[3] = {1.3f, 0.75f, 1.3f};
    kbody::drawn_scale(uneven, kbody::Factors{2.f, 0.5f, 1.f}, out);
    check(body_and_hands_agree(out) && out[1] == 2.6f,
          "an unevenly scaled entity with a shape: the largest axis the game draws, times the height, on every axis");
    const float close_axes[3] = {1.f, 1.0005f, 0.9995f};
    check(kbody::game_drawn_scale(close_axes) == 1.0005f && kbody::game_drawn_scale(close_axes) == model_scale(close_axes),
          "axes within the game's 0.1 %: their largest, as the game takes it");
    const float mirrored[3] = {-1.f, -1.f, -1.f}, flipped[3] = {1.f, -2.f, 1.f};
    check(kbody::game_drawn_scale(mirrored) == -1.f && kbody::game_drawn_scale(flipped) == 2.f,
          "the game's sign rule: a uniform scale as it is, an uneven one by magnitude");
    int apart = 0;
    for (const float h : {0.25f, 0.8f, 1.f, 1.2f, 3.f})
        for (const float w : {0.5f, 0.9f, 1.f, 1.048f, 1.6f})
            for (const float* c : {one, big, uneven}) {
                kbody::drawn_scale(c, kbody::Factors{h, w, 1.f}, out);
                if (!body_and_hands_agree(out) || model_scale(out) != kbody::game_drawn_scale(c) * h) ++apart;
            }
    check(apart == 0, "every shape on every scale: the body is drawn at its height and the hands agree with it");
    kbody::drawn_scale(uneven, kbody::Factors{1.5f, 0.8f, 9.f}, out);
    const float first = out[1];
    kbody::drawn_scale(uneven, kbody::Factors{1.5f, 0.8f, 9.f}, out);
    check(out[1] == first, "set, not multiplied: the same input gives the same output");
    check(kbody::unit_drawn(kbody::Factors{1.f, 1.f, 2.f}) && !kbody::unit(kbody::Factors{1.f, 1.f, 2.f}),
          "a labels-only shape draws at the game's size");
    check(kbody::unit_drawn(kbody::Factors{1.f, 1.3f, 1.f}) && !kbody::unit(kbody::Factors{1.f, 1.3f, 1.f}),
          "a width-only shape draws at the game's size (the stage leaves it alone)");
}

struct Ui {
    float hb_local[3], hb_world[3], pad0[4];
    float ip_local[3], ip_world[3], pad1[4];
};
static_assert(sizeof(Ui) == 80, "the UiOffsets fixture is 80 bytes like the game's");

kbody::LabelLayout ui_layout() {
    const uint32_t vec[4] = {offsetof(Ui, hb_local), offsetof(Ui, hb_world), offsetof(Ui, ip_local), offsetof(Ui, ip_world)};
    kbody::LabelLayout l;
    check(kbody::label_layout(sizeof(Ui), vec, &l), "the fixture layout is accepted");
    return l;
}

void labels() {
    kbody::LabelLayout l;
    const uint32_t vec[4] = {0, 12, 40, 52};
    check(!kbody::label_layout(0, vec, &l) && !kbody::label_layout(kbody::kLabelMax + 1, vec, &l), "bad sizes are refused");
    const uint32_t over[4] = {0, 12, 40, 70};
    check(!kbody::label_layout(80, over, &l), "a vector past the end is refused");
    l = ui_layout();

    Ui game{};
    game.hb_local[1] = 2.f;
    game.hb_world[1] = 0.25f;
    game.ip_local[1] = 1.f;
    game.pad0[0] = 42.f;  // not an offset: never scaled
    Ui ui = game;
    kbody::LabelMemos m;
    auto* p = reinterpret_cast<uint8_t*>(&ui);
    kbody::scale_labels(reinterpret_cast<const uint8_t*>(&game), p, l, std::numeric_limits<float>::max());
    check(std::memcmp(&ui, &game, sizeof ui) == 0, "overflow leaves all four label offsets intact");
    check(m.visit(1, p, l, 1.f, 1) == kbody::LabelDone::None && m.size() == 0, "factor 1 without a memo: nothing");
    check(m.visit(1, p, l, 1.5f, 1) == kbody::LabelDone::Wrote && ui.hb_local[1] == 3.f && ui.hb_world[1] == 0.375f &&
              ui.ip_local[1] == 1.5f && ui.pad0[0] == 42.f,
          "the four offsets times the factor, nothing else");
    check(m.visit(1, p, l, 1.5f, 2) == kbody::LabelDone::Wrote && ui.hb_local[1] == 3.f, "a second pass does not compound");
    check(m.visit(1, p, l, 2.f, 3) == kbody::LabelDone::Wrote && ui.hb_local[1] == 4.f, "a new factor scales the game's value");
    // The game set the entity anew (it came into view again): take its values as the original.
    Ui fresh = game;
    fresh.hb_local[1] = 5.f;
    ui = fresh;
    check(m.visit(1, p, l, 2.f, 4) == kbody::LabelDone::Retaken && ui.hb_local[1] == 10.f, "the game's new values are retaken");
    check(m.visit(1, p, l, 1.f, 5) == kbody::LabelDone::Restored && ui.hb_local[1] == 5.f && m.size() == 0,
          "factor 1 restores the game's values and forgets the entity");
    check(std::memcmp(&ui, &fresh, sizeof ui) == 0, "byte for byte the game's");

    // An entity the passes no longer see is gone.
    ui = game;
    Ui other = game;
    check(m.visit(1, p, l, 1.5f, 6) == kbody::LabelDone::Wrote, "entity 1");
    check(m.visit(2, reinterpret_cast<uint8_t*>(&other), l, 1.5f, 6) == kbody::LabelDone::Wrote, "entity 2");
    check(m.visit(1, p, l, 1.5f, 7) == kbody::LabelDone::Wrote && m.prune(7) == 1 && m.size() == 1, "prune drops unseen");
    // Factor 1 on bytes the game changed: forgotten, the game's bytes left alone.
    Ui changed = game;
    changed.hb_local[1] = 9.f;
    ui = changed;
    check(m.visit(1, p, l, 1.f, 8) == kbody::LabelDone::None && ui.hb_local[1] == 9.f && m.size() == 0,
          "factor 1 after the game rewrote it: left as the game wrote it");
    m.clear();
    check(m.size() == 0, "clear");
}

void passes() {
    kbody::PassPlan p;
    check(p.next(1, 0, false, false, 20) == 0, "nothing changed, nothing scaled: no pass");
    const uint64_t a = p.next(2, 1, true, false, 20);
    check(a != 0 && p.pending() == a, "a table change plans a pass");
    const uint64_t b = p.next(3, 1, true, false, 20);
    check(b != 0 && b != a, "a pass that did not run is planned again");
    check(p.next(4, 1, true, true, 20) == 0, "once it ran the table is clean");
    check(p.next(20, 1, true, false, 20) != 0, "every 20 steps while anything is scaled");
    check(p.next(21, 1, true, true, 20) == 0 && p.next(40, 1, false, false, 20) == 0, "not while nothing is scaled");
    check(p.next(41, 2, false, false, 20) != 0, "a change that removed the last row still plans a pass (to restore)");
    p.reset();
    check(p.next(42, 0, false, false, 20) == 0, "reset");
}

// Readers on several threads against a writer that republishes: every read is one whole published row, and the reads
// really race the writes. Each reader reads only while the writer runs (it stops when the writer is done), and the
// writer goes on past min_rounds until every reader has read rows of two different publishes, so each reader's reads
// were interleaved with at least one publish. A busy runner only makes it take longer; the deadline is for a hang.
void concurrent(int min_rounds) {
    constexpr int kReaders = 4;
    kbody::Table t;
    std::atomic<bool> stop{false};
    std::atomic<int> started{0}, raced{0};
    std::atomic<uint64_t> reads{0}, torn{0};
    std::vector<std::thread> readers;
    for (int k = 0; k < kReaders; ++k) {
        readers.emplace_back([&] {
            kbody::Factors f;
            uint64_t n = 0;
            uint32_t seen = 0;  // bit v: this reader read a row of a publish with value v (1..7)
            bool counted = false;
            started.fetch_add(1);
            while (!stop.load()) {
                for (uint32_t e = 1; e <= 64; ++e) {
                    if (!t.find(e, &f)) continue;
                    ++n;
                    if (!(f.height == f.width && f.width == f.labels && f.height >= 1.f && f.height <= 7.f)) {
                        torn.fetch_add(1);
                        continue;
                    }
                    seen |= 1u << static_cast<uint32_t>(f.height);
                }
                if (!counted && std::popcount(seen) >= 2) {
                    counted = true;
                    raced.fetch_add(1);
                }
            }
            reads.fetch_add(n);
        });
    }
    while (started.load() < kReaders) std::this_thread::yield();  // the writer races readers that run
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(120);
    std::vector<kbody::Table::Entry> rows;
    int round = 0;
    for (; round < min_rounds || raced.load() < kReaders; ++round) {
        if (std::chrono::steady_clock::now() > deadline) break;
        const float v = 1.f + static_cast<float>(round % 7);
        rows.assign(round % 3 == 0 ? 32 : 64, kbody::Table::Entry{});
        for (uint32_t i = 0; i < rows.size(); ++i) rows[i] = {i + 1, {v, v, v}};
        check(t.publish(rows), "publish while readers read");
        std::this_thread::yield();
    }
    stop.store(true);
    for (auto& th : readers) th.join();
    check(torn.load() == 0, "no reader saw a mixed row");
    check(raced.load() == kReaders, "every reader read rows of two different publishes while the writer published");
    std::printf("body-scale: %d publishes raced %d readers (%llu reads)\n", round, kReaders,
                static_cast<unsigned long long>(reads.load()));
}
}  // namespace

int main(int argc, char** argv) {
    const bool threads_only = argc > 1 && std::strcmp(argv[1], "--threads-only") == 0;
    if (!threads_only) {
        table_basics();
        owners_rules();
        drawn();
        labels();
        passes();
    }
    concurrent(threads_only ? 1000 : 400);
    if (g_fail) {
        std::fprintf(stderr, "body-scale: %d failure(s)\n", g_fail);
        return 1;
    }
    std::printf("body-scale: PASS\n");
    return 0;
}
