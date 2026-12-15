// SPDX-License-Identifier: MIT
// S9 (included by ui_values_test.cpp): ui.tooltip.perks, Kiln.Blocks' Items.SetPerk on the client (kiln b-perk-rows,
// Pawz's report). The item detail reads an item's perks in two walks over the item type's ItemInfo.perkIds: the stats
// builder's enhancement rows (ui/DetailPerkRows: r8 = r13 + perkIds, stored to its frame and read per slot) and the
// damage-kind shares (ui/DetailPerkShares: r13 = rdi + perkIds, +4 per slot; r15 the record). Scripted here as the client
// runs them, inside the scripted ItemDetail (the tooltip tests'), with the slot capture of the detail-server tests proving
// which copy is the local player's.

namespace perkstest {

constexpr int64_t kPerkIds = 0x65c;  // ItemInfo.perkIds on 27054636..27234833
constexpr uint32_t kTypePerks[KUI_PERK_SLOTS] = {0x501, 0x502, 0x503, 0, 0};  // the item type's three perks
constexpr uint32_t kStatPerk = 0x1001;    // a stat perk (+10 % ice damage)
constexpr uint32_t kSkillPerk = 0x2002;   // a skill-buff perk (Necromancer on a wand)

alignas(16) uint8_t g_info[0x700];   // the client ItemInfo of the item
alignas(16) uint8_t g_model[0x10];   // the stats model: its first qword is the record

struct Walks {
    std::vector<uint32_t> rows, shares;  // the ids each walk got (an id 0 is a slot the game leaves out)
    bool rows_steered = false, shares_steered = false;
};
std::vector<Walks> g_walks;

// Both walks of one ItemDetail occurrence for `rec`, with the record's own bound (its available count).
void walk(const uint8_t* rec) {
    Walks w;
    const uint8_t available = rec[0x2d];
    put(g_model, 0, addr(rec));
    KilnRegisters r{};
    r.r13 = addr(g_info);
    r.r8 = r.r13 + kPerkIds;  // lea r8, [r13+perkIds]
    r.rdi = addr(g_model);
    if (KilnMidFn fn = mid_at("ui.tooltip/DetailPerkRows")) fn(&r, nullptr);
    const uintptr_t frame_slot = r.r8;  // mov [rbp-0x80], r8: every slot read and the row's id come from it
    w.rows_steered = frame_slot != addr(g_info) + kPerkIds;
    for (uint32_t i = 0; i < available; ++i) {
        uint32_t id = 0;
        std::memcpy(&id, reinterpret_cast<const void*>(frame_slot + 4 * i), 4);
        if (id) w.rows.push_back(id);  // PerkRegistryFind(0) is null: no row
    }
    KilnRegisters s{};
    s.rdi = addr(g_info);
    s.r13 = s.rdi + kPerkIds;  // lea r13, [rdi+perkIds]
    s.r15 = addr(rec);
    const KilnMidFn shares = mid_at("ui.tooltip/DetailPerkShares");
    for (uint32_t i = 0; i < available; ++i) {
        if (shares) shares(&s, nullptr);  // the mid is the slot read inside the loop: it runs on every pass
        if (i == 0) w.shares_steered = s.r13 != addr(g_info) + kPerkIds;
        uint32_t id = 0;
        std::memcpy(&id, reinterpret_cast<const void*>(s.r13), 4);
        if (id) w.shares.push_back(id);
        s.r13 += 4;
        s.rdi &= ~uintptr_t{0xff};  // xor dil, dil: rdi is the ItemInfo on the first pass only
    }
    g_walks.push_back(w);
}

struct PerksScript {
    uint32_t mask = 0;
    uint32_t perks[KUI_PERK_SLOTS] = {};
    uint32_t entity = 900;     // the copy whose perks the server changed (Kiln.Blocks acts on a proven copy only)
    bool proven_only = true;
    KilnResult rc = KILN_OK;
    uint32_t extra_mask = 0;   // bits the provider sets on top (an invalid one: a fault)
    uint32_t reserved = 0;
    int calls = 0;
    KilnUiItemView view{};
    KilnUiPerkSlots in{};
};
KilnResult KILN_CALL perks_provider(const KilnUiProviderContext*, const KilnUiItemView* v, KilnUiPerkSlots* s, void* user) {
    auto* p = static_cast<PerksScript*>(user);
    ++p->calls;
    p->view = *v;
    p->in = *s;
    if (p->rc != KILN_OK) return p->rc;
    if (p->proven_only && (!(v->flags & KUI_SERVER_ENTITY) || v->server_entity != p->entity)) return KILN_OK;
    for (uint32_t i = 0; i < KUI_PERK_SLOTS; ++i)
        if ((p->mask >> i) & 1) {
            s->mask |= 1u << i;
            s->perks[i] = p->perks[i];
        }
    s->mask |= p->extra_mask;
    s->reserved = p->reserved;
    return KILN_OK;
}
KilnHandle add_perks(KilnOwner o, PerksScript* s, uint32_t item = 0, uint32_t flags = KUI_PERKS_SERVER_ENTITY) {
    auto r = reg_record();
    return T()->tooltip_perks(o, item, flags, &perks_provider, s, &r) == KILN_OK && r.ok ? r.handle : 0;
}

// A lines provider as Kiln.Blocks' fallback lines: it asks which slots the game's rows showed from the copy.
struct ShownScript {
    uint32_t mask = 0xffffffffu;
    KilnResult rc = KILN_ERR_INTERNAL;
    int calls = 0;
};
KilnResult KILN_CALL shown_lines(const KilnUiProviderContext*, const KilnUiItemView*, KilnUiLineWriter*, void* user) {
    auto* s = static_cast<ShownScript*>(user);
    ++s->calls;
    s->rc = T()->tooltip_perks_shown(&s->mask);
    return KILN_OK;
}

bool g_qualified = true;
bool (*g_qualified_before)(const char*, std::string*) = nullptr;
bool fake_qualified(const char* f, std::string* why) {
    if (std::string(f) == "ui.tooltip.perks" && !g_qualified) {
        if (why) *why = "client a1b2c3d4 is none of the measured builds (598f0973, 12360f80)";
        return false;
    }
    return true;
}

FakeSlot g_slot;
std::vector<FakeSlotDesc*> g_frame;

void prime(bool qualified = true) {
    prime_detail_server();
    fake::symbols["ui/DetailPerkRows"] = 0x140b25128ull;
    fake::symbols["ui/DetailPerkShares"] = 0x140dbc9e2ull;
    fake::constants["ui/info.perkIds"] = kPerkIds;
    fake::rows.insert("ui.tooltip.perks");
    set_installer(kListPerks, &kiln::uivalues::tt::install_perks_list);
    g_qualified = qualified;
    Env& e = env();
    if (!g_qualified_before) g_qualified_before = e.qualified;
    e.qualified = &fake_qualified;
    e.call_perks = [](KilnUiPerksFn fn, const KilnUiProviderContext* c, const KilnUiItemView* v, KilnUiPerkSlots* s,
                      void* user, KilnResult* rc) {
        try {
            *rc = fn(c, v, s, user);
            return true;
        } catch (...) {
            return false;
        }
    };
    std::memset(g_info, 0, sizeof g_info);
    for (uint32_t i = 0; i < KUI_PERK_SLOTS; ++i) put(g_info, static_cast<size_t>(kPerkIds) + 4 * i, kTypePerks[i]);
    g_walks.clear();
    g_detail_stats = &walk;
    g_frame = {desc(&g_slot, 0x5000, 0, 0xAA, 900),    // the local player's sword (the copy Items.SetPerk changed)
               desc(&g_slot, 0x5000, 1, 0xAA, 901),    // a second copy of the same sword, unchanged
               desc(&g_slot, 0x6000, 0, 0xBB, 950),    // an item in a chest
               desc(&g_slot, 0x7000, 0, 0xCC, 960)};   // another holder's (another player's) item
    g_slots_play.set_models({{77, {{0x5000, 0, 0xAA, 1, 900}, {0x5000, 1, 0xAA, 1, 901}}},
                             {99, {{0x6000, 0, 0xBB, 1, 950}}},
                             {55, {{0x7000, 0, 0xCC, 1, 960}}}});
}
void done() {
    g_detail_stats = nullptr;
    if (g_qualified_before) env().qualified = g_qualified_before;
    put(g_tm->record, 0xbc, uint32_t{0});
}

// ItemDetail for one item, through the game's detail view (compact 0 unless set), the record's available count `avail`.
void show(uint32_t page, uint8_t index, uint32_t item, uint32_t pide, uint8_t avail = 3, uint32_t compact = 0) {
    fill_view_bytes(g_tm->record, page, index, item, 1, pide, 0, 0);
    put(g_tm->record, 0x2d, avail);
    put(g_tm->record, 0x2e, uint8_t{1});
    put(g_tm->record, 0xbc, compact);
    g_detail_hook(g_tm->record, 0);
}
const Walks& last() {
    static const Walks none;
    return g_walks.empty() ? none : g_walks.back();
}
bool type_rows(const Walks& w, uint8_t avail = 3) {
    std::vector<uint32_t> want;
    for (uint32_t i = 0; i < avail && i < KUI_PERK_SLOTS; ++i)
        if (kTypePerks[i]) want.push_back(kTypePerks[i]);
    return !w.rows_steered && !w.shares_steered && w.rows == want && w.shares == want;
}
bool info_untouched() {
    for (uint32_t i = 0; i < KUI_PERK_SLOTS; ++i)
        if (get<uint32_t>(g_info, static_cast<size_t>(kPerkIds) + 4 * i) != kTypePerks[i]) return false;
    return true;
}

void perks_install() {
    static_assert(offsetof(KilnUiValuesApi, subscribe_flags) == 168 && offsetof(KilnUiValuesApi, tooltip_perks) == 176 &&
                  offsetof(KilnUiValuesApi, tooltip_perks_shown) == 184 && sizeof(KilnUiValuesApi) == 208 &&
                  offsetof(KilnUiValuesApi, tooltip_stats) == 192 && offsetof(KilnUiValuesApi, tooltip_stat_shown) == 200);
    static_assert(sizeof(KilnUiPerkSlots) == 32 && offsetof(KilnUiPerkSlots, perks) == 8 &&
                  offsetof(KilnUiPerkSlots, reserved) == 28);
    prime();
    CHECK(T()->header.size == sizeof(KilnUiValuesApi) && T()->tooltip_perks && T()->tooltip_perks_shown,
          "perks: the two slots are appended and covered by header.size");
    const KilnOwner o = fake::owner("kiln.blocks");
    PerksScript s;
    auto r = reg_record();
    CHECK(T()->tooltip_perks(o, 0, 2, &perks_provider, &s, &r) == KILN_ERR_INVALID_ARGUMENT &&
              T()->tooltip_perks(0, 0, 0, &perks_provider, &s, &r) == KILN_ERR_INVALID_ARGUMENT &&
              T()->tooltip_perks(o, 0, 0, nullptr, &s, &r) == KILN_ERR_INVALID_ARGUMENT &&
              T()->tooltip_perks_shown(nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "perks: an unknown flag, owner 0, no callback and a null mask are argument errors");
    CHECK(!tooltip_perks_on() && !mid_at("ui.tooltip/DetailPerkRows") && add_perks(o, &s) != 0 && tooltip_perks_on() &&
              mid_at("ui.tooltip/DetailPerkRows") && mid_at("ui.tooltip/DetailPerkShares") && arm_tooltip() &&
              fake::logged("perk rows on") == 1,
          "perks: the first provider installs both walks' sites and the ItemDetail link");
    CHECK(slot_hooks_installed() > 0, "perks: KUI_PERKS_SERVER_ENTITY brings in the slot capture (the copy's proof)");
    uint32_t m = 7;
    CHECK(T()->tooltip_perks_shown(&m) == KILN_ERR_UNAVAILABLE && m == 0,
          "perks: outside an item detail occurrence nothing was shown (UNAVAILABLE, 0)");
    done();

    // an unqualified build: refused cleanly, nothing hooked, the row off with sigdb's reason (Kiln.Blocks' lines stay)
    prime(false);
    PerksScript u;
    auto r2 = reg_record();
    CHECK(T()->tooltip_perks(fake::owner("kiln.blocks"), 0, KUI_PERKS_SERVER_ENTITY, &perks_provider, &u, &r2) ==
                  KILN_ERR_UNAVAILABLE &&
              !tooltip_perks_on() && !mid_at("ui.tooltip/DetailPerkRows") && !mid_at("ui.tooltip/DetailPerkShares") &&
              fake::logged("perk walks are not measured on this client build: client a1b2c3d4 is none") == 1 &&
              fake::rows_off == std::vector<std::string>{"ui.tooltip.perks"},
          "unqualified build: UNAVAILABLE, no site hooked, the row reported off, kiln.log says why");
    done();

    // the row off (held, or the sigdb feature not resolved): refused, nothing hooked
    prime();
    fake::rows.erase("ui.tooltip.perks");
    PerksScript h;
    CHECK(add_perks(fake::owner("kiln.blocks"), &h) == 0 && !mid_at("ui.tooltip/DetailPerkRows"),
          "row off: the provider is refused and nothing is hooked");
    done();

    // a walk's symbol missing: refused with the reason
    prime();
    fake::symbols.erase("ui/DetailPerkShares");
    CHECK(add_perks(fake::owner("kiln.blocks"), &h) == 0 && !tooltip_perks_on() &&
              fake::logged("the item detail's perk walks did not resolve") == 1,
          "missing site: refused, the game's rows stay");
    done();
}

// Pawz's report: Items.SetPerk gave one copy other perks, the server's slots are right, but the game's rows showed the
// type's. Every perk kind, a suppressed slot, a slot added where the type has none, and a slot given back.
void perks_rows_follow_the_copy() {
    prime();
    const KilnOwner o = fake::owner("kiln.blocks");
    PerksScript s;
    s.mask = 0b1111;
    s.perks[0] = kStatPerk;   // a stat perk in place of the type's first
    s.perks[1] = kSkillPerk;  // a skill-buff perk (Necromancer) in place of the second
    s.perks[2] = 0;           // the third suppressed (SetPerk "none")
    s.perks[3] = kStatPerk;   // a perk where the type has none (the record makes four slots available)
    ShownScript shown;
    auto lr = reg_record();
    CHECK(add_perks(o, &s) != 0 &&
              T()->tooltip_lines_native(o, 0, KUI_LINES_IN_GAME_TOOLTIP | KUI_LINES_SERVER_ENTITY, &shown_lines, &shown,
                                        &lr) == KILN_OK &&
              arm_tooltip(),
          "copy: a perks provider and a lines provider register");
    slot_capture_armed();  // the slot capture's hooks reach the game (the proof table)
    publish_frame(g_frame);
    const size_t writes = fake::writes;
    show(0x5000, 0, 0xAA, 900, 4);
    CHECK(s.calls == 1 && s.view.server_entity == 900 && (s.view.flags & KUI_SERVER_ENTITY) && s.in.size == sizeof s.in &&
              s.in.mask == 0,
          "copy: the provider runs once at ItemDetail's entry and sees the proven copy (entity 900)");
    CHECK(last().rows_steered && last().rows == (std::vector<uint32_t>{kStatPerk, kSkillPerk, kStatPerk}),
          "copy: the enhancement rows show the copy's perks: the stat perk, the skill-buff perk, no row for the "
          "suppressed slot, the added fourth");
    CHECK(last().shares_steered && last().shares == last().rows,
          "copy: the damage shares (the main number, its compare, the breakdown) count the same perks");
    CHECK(shown.calls == 1 && shown.rc == KILN_OK && shown.mask == 0b1111,
          "copy: the lines provider learns which slots the rows showed from the copy (0b1111: its lines for them go)");
    CHECK(info_untouched() && fake::writes == writes,
          "copy: no game memory written (the item type's perk ids stay; only the walks' registers point elsewhere)");

    // the second copy of the same sword, the chest's item, another holder's item: the type's rows
    show(0x5000, 1, 0xAA, 901, 4);
    const Walks second = last();
    show(0x7000, 0, 0xCC, 960, 3);
    CHECK(type_rows(second, 4) && type_rows(last()) && shown.mask == 0,
          "other copies: an unchanged copy of the same item and another player's item keep the type's rows (shown 0)");
    // a recipe (synthetic: no entity) and an unproven copy (an entity the last frame did not draw)
    show(0, 0, 0xAA, 0, 3);
    const Walks recipe = last();
    show(0x5000, 3, 0xAA, 977, 3);
    CHECK(type_rows(recipe) && type_rows(last()), "recipes and unproven copies keep the type's rows");

    // a slot given back to its type (its own id), the rest left as the type's: the rows are the type's
    s.mask = 0b0010;
    s.perks[1] = kTypePerks[1];
    show(0x5000, 0, 0xAA, 900, 3);
    CHECK(last().rows_steered && last().rows == (std::vector<uint32_t>{0x501, 0x502, 0x503}) && shown.mask == 0b0010,
          "given back: the slot shows the type's perk again (the row is the game's own)");

    // only the slots the game walks: a replaced slot past the record's available count is not shown
    s.mask = 0b10000;
    s.perks[4] = kSkillPerk;
    show(0x5000, 0, 0xAA, 900, 3);
    CHECK(last().rows == (std::vector<uint32_t>{0x501, 0x502, 0x503}) && shown.mask == 0,
          "bound: slot 5 past three available slots shows nothing (shown 0: its line stays)");
    // a record whose available count is above Kiln's five slots: never redirected
    s.mask = 0b0001;
    s.perks[0] = kStatPerk;
    show(0x5000, 0, 0xAA, 900, 6);
    CHECK(!last().rows_steered && !last().shares_steered && shown.mask == 0,
          "bound: more than five available slots: the walks stay the game's (shown 0)");
    done();
}

// The view's forms and the occurrence's edges: the container's compact popup, an ItemDetail that returns early, two
// views in one frame, nested views (each its own), a walk outside ItemDetail.
void perks_occurrences() {
    prime();
    const KilnOwner o = fake::owner("kiln.blocks");
    PerksScript s;
    s.mask = 0b0001;
    s.perks[0] = kSkillPerk;
    ShownScript shown;
    auto lr = reg_record();
    add_perks(o, &s);
    T()->tooltip_lines_native(o, 0, KUI_LINES_IN_GAME_TOOLTIP | KUI_LINES_SERVER_ENTITY, &shown_lines, &shown, &lr);
    arm_tooltip();
    slot_capture_armed();  // the slot capture's hooks reach the game (the proof table)
    publish_frame(g_frame);

    // the chest's hover popup (compact view): the same rows
    show(0x5000, 0, 0xAA, 900, 3, 2);
    CHECK(last().rows_steered && last().rows.front() == kSkillPerk && last().shares.front() == kSkillPerk &&
              shown.mask == 0b0001,
          "popup: the compact hover view reads the copy's perks too");
    // compact 4: ItemDetail builds the stats and returns before its content; the next occurrence starts afresh
    g_walks.clear();
    shown.calls = 0;
    show(0x5000, 0, 0xAA, 900, 3, 4);
    CHECK(g_walks.size() == 1 && last().rows_steered && shown.calls == 0, "early return: the walk of that occurrence only");
    show(0x7000, 0, 0xCC, 960, 3);
    CHECK(type_rows(last()) && shown.mask == 0, "early return: the next item's occurrence has nothing of it");
    // after ItemDetail returned, the same record walked again (outside any occurrence): the type's ids
    walk(g_tm->record);
    CHECK(type_rows(last()), "outside ItemDetail: a walk of the same record is the game's");

    // two views in one frame: the hovered copy, then the equipped item it is compared with, then the copy again
    g_walks.clear();
    const int calls = s.calls;
    show(0x5000, 0, 0xAA, 900, 3);
    show(0x5000, 1, 0xAA, 901, 3);
    show(0x5000, 0, 0xAA, 900, 3);
    CHECK(g_walks.size() == 3 && g_walks[0].rows_steered && g_walks[0].rows.front() == kSkillPerk && type_rows(g_walks[1]) &&
              g_walks[2].rows_steered && s.calls == calls + 3,
          "two views in one frame: each its own (the changed copy, the unchanged one, the changed one again; the provider "
          "once per view)");

    // nested (the raw ItemDetail link: the innermost): an unchanged item's detail inside the changed copy's, and back
    alignas(16) uint8_t inner[0x200]{};
    put(inner, 0x170, addr(&g_tm->mode));
    fill_view_bytes(inner, 0x7000, 0, 0xCC, 1, 960, 0, 0);
    put(inner, 0x2d, uint8_t{3});
    g_walks.clear();
    g_nested_tooltip_record = inner;
    show(0x5000, 0, 0xAA, 900, 3);
    CHECK(g_walks.size() == 2 && type_rows(g_walks[0]) && g_walks[1].rows_steered && g_walks[1].rows.front() == kSkillPerk,
          "nested: the inner (unchanged) item keeps the type's rows, the outer copy shows its own after it");
    fill_view_bytes(inner, 0x5000, 0, 0xAA, 1, 900, 0, 0);
    put(inner, 0x2d, uint8_t{3});
    g_walks.clear();
    g_nested_tooltip_record = inner;
    show(0x7000, 0, 0xCC, 960, 3);
    CHECK(g_walks.size() == 2 && g_walks[0].rows_steered && g_walks[0].rows.front() == kSkillPerk && type_rows(g_walks[1]),
          "nested: the changed copy inside another item's view shows its own, the outer one the type's");
    // the raw link keeps the outer occurrences too (DetailCopy::outer): the outer copy's walk under the open inner view
    fill_view_bytes(inner, 0x7000, 0, 0xCC, 1, 960, 0, 0);
    put(inner, 0x2d, uint8_t{3});
    g_walks.clear();
    g_nested_tooltip_record = inner;
    g_detail_stats = +[](const uint8_t* rec) {
        walk(rec);
        if (rec != g_tm->record) walk(g_tm->record);  // inside the inner view: a walk of the outer copy's record
    };
    show(0x5000, 0, 0xAA, 900, 3);
    g_detail_stats = &walk;
    CHECK(g_walks.size() == 3 && type_rows(g_walks[0]) && g_walks[1].rows_steered &&
              g_walks[1].rows.front() == kSkillPerk && g_walks[2].rows_steered && g_walks[2].rows.front() == kSkillPerk,
          "nested (raw link): the outer copy's walk under the open inner view finds its own, the inner keeps the type's");

    // threads: a walk of the copy's record on another thread while its view is open keeps the game's ids
    g_walks.clear();
    g_detail_stats = +[](const uint8_t* rec) {
        std::thread([rec] { walk(rec); }).join();
        walk(rec);
    };
    show(0x5000, 0, 0xAA, 900, 3);
    g_detail_stats = &walk;
    CHECK(g_walks.size() == 2 && type_rows(g_walks[0]) && g_walks[1].rows_steered && g_walks[1].rows.front() == kSkillPerk,
          "threads: another thread's walk of the same record reads the type's ids, the view's own thread the copy's");

    // the gate-function link keeps every occurrence: an outer copy's walk while a nested one is open finds its own
    alignas(16) uint8_t outer[0x200]{}, other[0x200]{};
    put(outer, 0x170, addr(&g_tm->mode));
    put(other, 0x170, addr(&g_tm->mode));
    fill_view_bytes(outer, 0x5000, 0, 0xAA, 1, 900, 0, 0);
    fill_view_bytes(other, 0x7000, 0, 0xCC, 1, 960, 0, 0);
    put(outer, 0x2d, uint8_t{3});
    put(other, 0x2d, uint8_t{3});
    g_walks.clear();
    detail_before_impl(addr(outer));
    detail_before_impl(addr(other));
    walk(outer);
    walk(other);
    detail_after_impl();
    walk(outer);
    detail_after_impl();
    walk(outer);
    CHECK(g_walks.size() == 4 && g_walks[0].rows_steered && g_walks[0].rows.front() == kSkillPerk && type_rows(g_walks[1]) &&
              g_walks[2].rows_steered && type_rows(g_walks[3]) && !current_detail(),
          "nested (gate link): the outer copy's walk finds its occurrence under the inner one, the inner keeps the type's, "
          "and after both returned the record's walk is the game's");
    done();
}

// The chain, perks providers alone (no lines or values provider has loaded the item view for them): item filters,
// refusals, faults, providers that did not ask for the entity.
void perks_providers() {
    prime();
    const KilnOwner o = fake::owner("kiln.blocks");
    PerksScript first, refuse, bad, other_item, blind;
    first.mask = 0b0001;
    first.perks[0] = kStatPerk;
    refuse.rc = KILN_ERR_UNAVAILABLE;
    refuse.mask = 0b0010;
    refuse.perks[1] = kSkillPerk;
    bad.extra_mask = 1u << 5;  // no sixth slot
    other_item.mask = 0b0100;
    other_item.perks[2] = kSkillPerk;
    add_perks(o, &first);
    add_perks(o, &refuse);
    add_perks(o, &bad);
    add_perks(o, &other_item, 0xBB);
    add_perks(o, &blind, 0, 0);  // did not ask for the entity
    arm_tooltip();
    slot_capture_armed();  // the slot capture's hooks reach the game (the proof table)
    publish_frame(g_frame);
    show(0x5000, 0, 0xAA, 900, 3);
    CHECK(last().rows == (std::vector<uint32_t>{kStatPerk, 0x502, 0x503}) && refuse.calls == 1 && other_item.calls == 0,
          "chain: the first provider's slot holds; a refusal keeps the slots before it; another item's provider is skipped");
    CHECK(fake::logged("wrote invalid perk slots") == 1 && bad.in.mask == 0b0001,
          "chain: a mask bit past slot 5 is an invalid edit (a fault); each provider sees the slots so far");
    CHECK(blind.calls == 1 && blind.view.server_entity == 0 && !(blind.view.flags & KUI_SERVER_ENTITY) &&
              blind.in.mask == 0b0001,
          "chain: a provider that did not ask for the server entity sees it clear (kiln#249)");
    // a nonzero reserved field (with a valid slot beside it): the whole edit goes (kiln.log says so once per run of faults)
    bad.extra_mask = 0;
    bad.reserved = 7;
    bad.mask = 0b0100;
    bad.perks[2] = kSkillPerk;
    blind.calls = 0;
    show(0x5000, 0, 0xAA, 900, 3);
    CHECK(last().rows == (std::vector<uint32_t>{kStatPerk, 0x502, 0x503}) && blind.calls == 1 && blind.in.mask == 0b0001,
          "chain: a nonzero reserved field is an invalid edit (its slot is not taken)");
    done();
}

// The stats model belongs to a single call. Populate the same two small arrays the game returns.
void copy_stats_test() {
    prime();
    using namespace kiln::uivalues::tt::copy_stats;
    fake::symbols["ui/DetailStatsModel"] = 0x140c1d351ull;
    fake::rows.insert("ui.tooltip.stats");
    set_installer(kListStats, &install);
    for (const auto& [name, offset] : std::map<std::string, int>{
             {"hasStats", 8}, {"primaryType", 9}, {"primaryId", 16}, {"primaryVal", 20}, {"secondaryId", 24},
             {"hasSecondary", 32}, {"statRows", 40}, {"statCount", 48}, {"statCap", 56}, {"statInline", 80},
             {"buffRows", 720}, {"buffCount", 728}, {"buffCap", 736}, {"buffInline", 760}, {"hasBuff", 1400},
             {"appliedBuff", 2008}, {"buffDuration", 2016}})
        fake::constants["ui/statsModel." + name] = offset;
    env().call_stats = [](KilnUiStatsFn fn, const KilnUiItemView* v, KilnUiStatRows* rows, void* user, KilnResult* rc) {
        *rc = fn(v, rows, user);
        return true;
    };
    static KilnUiStatRow patch;
    patch = {17, 150, 0, 3};
    auto reg = reg_record();
    auto fn = +[](const KilnUiItemView* view, KilnUiStatRows* rows, void*) -> KilnResult {
        if (view->server_entity == 900) rows->rows[rows->count++] = patch;
        return KILN_OK;
    };
    CHECK(T()->tooltip_stats(fake::owner("kiln.blocks"), fn, nullptr, &reg) == KILN_OK && reg.ok && arm_tooltip(),
          "config rows arm with their own instance proof");
    slot_capture_armed();
    publish_frame(g_frame);
    alignas(16) static uint8_t model[2048];
    std::memset(model, 0, sizeof model);
    put(model, 8, uint8_t{1});
    put(model, 40, addr(model) + 80);
    put(model, 48, uint64_t{1});
    put(model, 56, uint64_t{16});
    put(model, 720, addr(model) + 760);
    put(model, 736, uint64_t{16});
    put(model, 80, uint32_t{17});
    put(model, 88, int32_t{5});
    static bool shown;
    g_detail_stats = +[](const uint8_t* rec) {
        put(model, 0, addr(rec));
        KilnRegisters r{};
        r.rax = addr(model);
        r.r15 = addr(g_info);
        if (auto hook = mid_at("ui.tooltip/CopyStats")) hook(&r, nullptr);
        shown = T()->tooltip_stat_shown(patch.label, patch.value) == KILN_OK;
    };
    auto raw = [](size_t offset) {
        int32_t n = 0;
        std::memcpy(&n, model + offset, sizeof n);
        return n;
    };
    show(0x5000, 1, 0xAA, 901);
    CHECK(!shown && raw(88) == 5, "a second copy of the type keeps its own stat");
    show(0x5000, 0, 0xAA, 900);
    CHECK(shown && raw(88) == 150 && T()->tooltip_stat_shown(17, 150) != KILN_OK,
          "only the proven occurrence receives and reports its stat");
    patch.value = 44;
    put(model, 117, uint8_t{1});
    show(0x5000, 0, 0xAA, 900);
    CHECK(!shown && raw(88) == 150 && raw(48) == 1, "a scaled row cannot be replaced or duplicated");
    put(model, 117, uint8_t{0});
    patch.label = 18;
    show(0x5000, 0, 0xAA, 900);
    CHECK(shown && raw(48) == 2 && raw(120) == 18 && raw(128) == 44 && model[156] == 1, "append a signed bonus");
    patch.label = 19;
    put(model, 48, uint64_t{16});
    show(0x5000, 0, 0xAA, 900);
    CHECK(!shown && raw(48) == 16, "full stat array retains its inline bound");
    put(model, 48, uint64_t{2});
    put(model, 1400, uint8_t{1});
    put(model, 728, uint64_t{1});
    put(model, 760, uint32_t{19});
    show(0x5000, 0, 0xAA, 900);
    CHECK(shown && raw(768) == 44, "buff row gets the config");
    put(model, 760, uint32_t{17});
    patch.label = 17;
    show(0x5000, 0, 0xAA, 900);
    CHECK(!shown && raw(88) == 150, "ambiguous labels stay untouched");
    patch = {0xc5da2855, 120, 0, 3};
    put(model, 9, uint8_t{4});
    put(model, 16, patch.label);
    put(model, 20, 80.0f);
    show(0x5000, 0, 0xAA, 900);
    CHECK(!shown && get<float>(model, 20) == 80.0f, "base bonus does not replace a calculated shield comparison");
    patch = {17, 83, 0, 3};
    put(model, 9, uint8_t{2});
    put(model, 16, patch.label);
    put(model, 760, uint32_t{19});
    show(0x5000, 0, 0xAA, 900);
    CHECK(!shown && raw(88) == 150 && get<float>(model, 20) == 80.0f,
          "a matching comparison label cannot be overwritten by a flat stat");
    put(model, 16, uint32_t{45});
    put(model, 24, patch.label);
    put(model, 32, uint8_t{1});
    show(0x5000, 0, 0xAA, 900);
    CHECK(!shown && raw(88) == 150, "secondary comparison operands also keep their own rows");
    put(model, 32, uint8_t{0});
    put(model, 9, uint8_t{0});
    put(model, 16, uint32_t{0});
    patch = {0xc5da2855, 65, 0, 3};
    put(model, 80, patch.label);
    show(0x5000, 0, 0xAA, 900);
    CHECK(shown && raw(88) == 65, "an ordinary flat block row outside the shield comparison is editable");
    put(model, 80, uint32_t{17});
    for (auto derived : {0x3ec16e84u, 0xbe5b2600u}) {
        patch = {derived, 5, 0, 3};
        put(model, 760, patch.label);
        show(0x5000, 0, 0xAA, 900);
        CHECK(!shown && raw(768) == 44, "pre-evaluated buff values keep the game's world multiplier");
    }
    put(model, 760, uint32_t{19});
    patch = {19, 5, 0, 3};
    put(model, 720, uintptr_t{1});
    show(0x5000, 0, 0xAA, 900);
    CHECK(!shown && raw(48) == 2, "never follow a foreign array pointer");
    put(model, 720, addr(model) + 760);
    patch = {0x86a75e07, 1250, 2, 0};
    show(0x5000, 0, 0xAA, 900);
    CHECK(!shown && raw(2016) == 0, "duration needs an applied buff");
    put(model, 2008, addr(g_info));
    put(model, 1400, uint8_t{0});
    show(0x5000, 0, 0xAA, 900);
    CHECK(!shown && raw(2016) == 0, "a stale pointer in an absent buff section cannot hide the timer fallback");
    put(model, 1400, uint8_t{1});
    show(0x5000, 0, 0xAA, 900);
    CHECK(shown && raw(2016) == 1250000000, "buff model duration is in nanoseconds");
    patch = {21, 10, 0, 3};
    put(model, 8, uint8_t{0});
    put(model, 48, uint64_t{0});
    put(model, 728, uint64_t{0});
    put(model, 1400, uint8_t{0});
    put(model, 2008, uintptr_t{0});
    show(0x5000, 0, 0xAA, 900);
    CHECK(shown && raw(48) == 1 && model[8] == 1 && raw(80) == 21 && raw(88) == 10,
          "first bonus activates the empty model's stats block");
    done();
}

void perks_tests() {
    copy_stats_test();
    perks_install();
    perks_rows_follow_the_copy();
    perks_occurrences();
    perks_providers();
}

}  // namespace perkstest
using perkstest::perks_tests;
