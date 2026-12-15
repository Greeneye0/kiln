// SPDX-License-Identifier: MIT
// kiln.visuals creature attachments (creature_attachments_core.h): which direct child of a creature is listed as a rigid
// visual attachment (fixtures: a stock weapon, a lantern, a weak spot, a VFX link, a merged/skinned part, a dedicated
// server without model data, a resolver that cannot answer), the typed slot catalog and the component hashes against the
// server type dump (sigdb/types/server/41bef056...json). Host-only.
#include <cstdio>
#include <cstring>

#include "../creature_attachments_core.h"

namespace {
int g_checks = 0;
#define CHECK(c)                                                                         \
    do {                                                                                 \
        ++g_checks;                                                                      \
        if (!(c)) {                                                                      \
            std::fprintf(stderr, "%s:%d: CHECK(%s) failed\n", __FILE__, __LINE__, #c); \
            return 1;                                                                    \
        }                                                                                \
    } while (0)

using kav::ChildFacts;
using kav::classify;
using kav::Verdict;

// A child that kiln.internal.model_ref resolved on a process with model data (a client or host).
ChildFacts read_model(uint32_t flags, int slot_component = 1) {
    ChildFacts f;
    f.has_template = true;
    f.slot_component = slot_component;
    f.resolved = true;
    f.model_flags = KILN_MODEL_HAS_TEMPLATE | KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_BOUNDS | flags;
    return f;
}

int test_hashes() {
    // The type dump's hashes of the components Kiln reads.
    CHECK(kav::ecs_hash("ServerSlotAttachment") == 0x430F162Du);
    CHECK(kav::ecs_hash("SlotAttachment") == 0x09561436u);
    CHECK(kav::ecs_hash("CombatFlags") == 0x8CF98906u);
    CHECK(kav::ecs_hash("DamageSusceptibility") == 0x7053C55Bu);
    CHECK(kav::fnv1a("keen::AttachmentSlot") == 0x222BE18Fu);
    return 0;
}

int test_fixtures() {
    // A stock weapon (Visuals_Sword_*: ModelResource, SlotAttachment HandR; docs/re/models.md): listed, rigid.
    {
        const auto c = classify(read_model(KILN_MODEL_HAS_GEOMETRY, 1));
        CHECK(c.verdict == Verdict::List);
        CHECK(c.flags == (KILN_VISUALS_ATTACH_RIGID | KILN_VISUALS_ATTACH_SERVER_SLOT));
    }
    // A lantern on the client-side slot component: listed, rigid, not SERVER_SLOT.
    {
        const auto c = classify(read_model(KILN_MODEL_HAS_GEOMETRY, 2));
        CHECK(c.verdict == Verdict::List);
        CHECK(c.flags == KILN_VISUALS_ATTACH_RIGID);
    }
    // A weak spot / hit zone (CombatFlags + DamageSusceptibility; docs/re/npc-internals.md:111): never listed, even with
    // a model.
    {
        ChildFacts f = read_model(KILN_MODEL_HAS_GEOMETRY);
        f.combat_helper = true;
        CHECK(classify(f).verdict == Verdict::Skip);
    }
    // A VFX link (no ModelResource) and an empty model reference: skipped.
    {
        ChildFacts f = read_model(0);
        f.model_flags = KILN_MODEL_HAS_TEMPLATE | KILN_MODEL_NO_RESOURCE;
        CHECK(classify(f).verdict == Verdict::Skip);
        f.model_flags = KILN_MODEL_HAS_TEMPLATE | KILN_MODEL_NO_MODEL;
        CHECK(classify(f).verdict == Verdict::Skip);
    }
    {
        ChildFacts f = read_model(KILN_MODEL_HAS_GEOMETRY);
        f.model_reason = KILN_MODEL_REASON_LAYOUT;
        CHECK(classify(f).verdict == Verdict::Fail);
        CHECK(classify(read_model(0)).verdict == Verdict::Fail);
    }
    // A merged/skinned part (its model has a skeleton): part of the body, skipped.
    CHECK(classify(read_model(KILN_MODEL_HAS_GEOMETRY | KILN_MODEL_SKINNED)).verdict == Verdict::Skip);
    // A model with no renderable LOD 0 mesh: nothing drawn, skipped.
    CHECK(classify(read_model(KILN_MODEL_EMPTY)).verdict == Verdict::Skip);
    // The dedicated server: the template names a model, the model is not resident (NO_MODEL_DATA): unknown.
    {
        ChildFacts f;
        f.has_template = true;
        f.slot_component = 1;
        f.resolved = true;
        f.model_flags = KILN_MODEL_HAS_TEMPLATE | KILN_MODEL_HAS_MODEL;
        f.model_reason = KILN_MODEL_REASON_NO_MODEL_DATA;
        const auto c = classify(f);
        CHECK(c.verdict == Verdict::Fail);
        CHECK(c.reason == KILN_VISUALS_ATTACH_MODEL);
        CHECK(!(c.flags & KILN_VISUALS_ATTACH_RIGID));
    }
    // A slot without a template has unknown geometry. An entity without a slot is unrelated.
    {
        ChildFacts f = read_model(KILN_MODEL_HAS_GEOMETRY);
        f.has_template = false;
        CHECK(classify(f).verdict == Verdict::Fail);
        f = read_model(KILN_MODEL_HAS_GEOMETRY, 0);
        CHECK(classify(f).verdict == Verdict::Skip);
    }
    // A missing template cannot prove absence.
    {
        ChildFacts f;
        f.has_template = true;
        f.slot_component = 1;
        CHECK(classify(f).verdict == Verdict::Fail);
    }
    // A resolver that cannot answer now: the whole list fails with MODEL (unsupported, never a shorter list).
    {
        ChildFacts f;
        f.has_template = true;
        f.slot_component = 2;
        const auto c = classify(f);
        CHECK(c.verdict == Verdict::Fail);
        CHECK(c.reason == KILN_VISUALS_ATTACH_MODEL);
    }
    // Resolved but neither a model nor a known absence: unknown.
    {
        ChildFacts f = read_model(0);
        f.model_flags = KILN_MODEL_HAS_TEMPLATE;
        CHECK(classify(f).verdict == Verdict::Fail);
    }
    return 0;
}

int test_slot_catalog() {
    kav::SlotCatalog cat;
    char out[32];
    CHECK(!cat.point(8, out, sizeof out));  // empty catalog: no name
    cat.add(0, "Root");
    cat.add(8, "HandR");
    cat.add(9, "HandL");
    cat.add(36, "Count");  // the enum's exclusive bound is not an attachment point
    CHECK(!cat.point(36, out, sizeof out));
    cat.add(8, "Other");   // a second name for a value: the first stays
    cat.add(-1, "Bad");    // out of a u8's range: ignored
    cat.add(256, "Bad");
    cat.add(3, "");        // empty: ignored
    CHECK(cat.count == 3);
    CHECK(cat.point(8, out, sizeof out) && std::strcmp(out, "HandR") == 0);
    CHECK(cat.point(0, out, sizeof out) && std::strcmp(out, "Root") == 0);
    CHECK(!cat.point(3, out, sizeof out));    // a value the build does not name: no label (the list fails LAYOUT)
    CHECK(!cat.point(300, out, sizeof out));
    char small[4];
    CHECK(cat.point(8, small, sizeof small) && std::strcmp(small, "Han") == 0);  // cut, NUL-terminated
    char none[1];
    CHECK(!cat.point(8, none, 0));
    char name[8];
    kav::copy_text(name, "Visuals_Sword");
    CHECK(std::strcmp(name, "Visuals") == 0);
    return 0;
}

int test_abi() {
    CHECK(sizeof(KilnVisualsAttachment) == 232);
    CHECK(sizeof(KilnVisualsAttachmentList) == 24);
    CHECK(offsetof(KilnVisualsApi, creature_attachments) == 88);
    CHECK(offsetof(KilnVisualsApi, creature_drawables) == 96 && offsetof(KilnVisualsApi, model_bounds) == 120);
    return 0;
}
}  // namespace

int main() {
    if (int rc = test_hashes()) return rc;
    if (int rc = test_fixtures()) return rc;
    if (int rc = test_slot_catalog()) return rc;
    if (int rc = test_abi()) return rc;
    std::printf("creature-attachments: %d checks passed\n", g_checks);
    return 0;
}
