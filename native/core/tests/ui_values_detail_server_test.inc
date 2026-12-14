// SPDX-License-Identifier: MIT
// S8 (included by ui_values_test.cpp): the server entity of a detail view's item (kiln#249). A detail-view provider that
// asked for it (tooltip_lines_native with KUI_LINES_SERVER_ENTITY, tooltip_values_flags with KUI_VALUES_SERVER_ENTITY, a
// KUI_DETAIL subscribe_flags with KUI_BAR_SERVER_ENTITY) sees the item's server entity (and flag 2) when the item sits in a
// slot of a holder #121 proves (the local player, the open container) in the last completed UI frame, and nothing
// otherwise; its registration installs the slot capture that proof reads. Every other provider (tooltip lines, tooltip
// values, a detail bar, a slot bar) sees it clear and installs no capture. Scripted against the real slot capture
// (GameUiFrame / ItemSlot) and the real ItemDetail links.

constexpr uint32_t kClientView = KUI_DETAIL_COPY | KUI_INVENTORY_SLOT | KUI_CLIENT_ENTITY;
constexpr uint32_t kProvenView = kClientView | KUI_SERVER_ENTITY;

struct ViewSeen {  // what a value provider was handed
    KilnUiItemView view{};
    int calls = 0;
};
KilnResult KILN_CALL scale_view_provider(const KilnUiProviderContext*, const KilnUiItemView* v, float*, void* user) {
    auto* s = static_cast<ViewSeen*>(user);
    s->view = *v;
    ++s->calls;
    return KILN_OK;
}

// A tooltip lines provider that asked for the server entity (and one that did not: add_lines).
KilnHandle add_lines_instance(KilnOwner o, LinesScript* s, uint32_t flags = KUI_LINES_SERVER_ENTITY) {
    auto r = reg_record();
    return T()->tooltip_lines_native(o, 0, flags, &lines_provider, s, &r) == KILN_OK && r.ok ? r.handle : 0;
}
// A tooltip values provider that asked for the server entity (flags 0: it did not, as tooltip_values).
KilnHandle add_values_instance(KilnOwner o, ViewSeen* s, uint32_t flags = KUI_VALUES_SERVER_ENTITY) {
    auto r = reg_record();
    return T()->tooltip_values_flags(o, 0, flags, &scale_view_provider, s, &r) == KILN_OK && r.ok ? r.handle : 0;
}
KilnHandle add_values_type_only(KilnOwner o, ViewSeen* s) {
    auto r = reg_record();
    return T()->tooltip_values(o, 0, &scale_view_provider, s, &r) == KILN_OK && r.ok ? r.handle : 0;
}
// A bar provider through subscribe_flags (KUI_DETAIL with KUI_BAR_SERVER_ENTITY: it asked).
KilnHandle add_bar_flags(KilnOwner o, Seen* s, uint32_t kind = KUI_DETAIL, uint32_t flags = KUI_BAR_SERVER_ENTITY) {
    auto r = reg_record();
    return T()->subscribe_flags(o, kind, 0, flags, &observe, s, &r) == KILN_OK && r.ok ? r.handle : 0;
}
// The detail view's bar for the local player's item 0xAA (entity 900) as the game draws it.
void draw_detail_bar(Seen& bar) {
    fill_bar(0.0f, 0, 100);
    fill_view_bytes(g_mem.record, 0x5000, 0, 0xAA, 1, 900, 0, 0);
    bar.view = KilnUiItemView{};
    bar.calls = 0;
    draw_detail();
}
size_t slot_hooks_installed() {
    size_t n = 0;
    for (const auto& r : fake::raws) n += r.label == "ui.values/ItemSlot" || r.label == "ui.values/GameUiFrame";
    return n + mids_labelled("SlotGeometry");
}

uint64_t g_detail_frame = 1000;
void publish_frame(std::vector<FakeSlotDesc*> script) {
    g_frame_script = std::move(script);
    ui_frame(++g_detail_frame);
}
// ItemDetail's record for one item, shown through the game's detail view as the tooltip tests do (compact 0, mode 0).
void show_detail(uint32_t page, uint8_t index, uint32_t item, uint32_t count, uint32_t pide) {
    fill_view_bytes(g_tm->record, page, index, item, count, pide, 0, 0);
    put(g_tm->record, 0x2d, uint8_t{3});
    put(g_tm->record, 0x2e, uint8_t{1});
    g_detail_hook(g_tm->record, 0);
}
// What the lines provider saw for one detail occurrence (zeroed, with calls 0, when it was not called).
KilnUiItemView lines_saw(LinesScript& s, uint32_t page, uint8_t index, uint32_t item, uint32_t count, uint32_t pide) {
    s.view = KilnUiItemView{};
    s.calls = 0;
    show_detail(page, index, item, count, pide);
    return s.view;
}

// The tooltip's environment (lines, values, bars) with the slot capture primed on top: the tooltip's UiApp reaches the
// play data of the slot tests, whose models name each page's holder.
void prime_detail_server() {
    prime_api();
    prime_slot_layout();
    put(g_tm->app, 0xd0, addr(g_mem.data));
    g_slots_play.set_models({{77, {{0x5000, 0, 0xAA, 1, 900}, {0x5001, 0, 0xAC, 5, 0}}},  // the local player
                             {99, {{0x6000, 0, 0xBB, 1, 950}}},                           // a chest
                             {55, {{0x7000, 0, 0xCC, 1, 960}}}});                         // another holder
    fake::screen.ui_state = KILN_UI_STATE_PLAY;
    fake::screen.hud_screen = 9;  // the backpack
    fake::target = 0;
    g_frame_script.clear();
    g_detail_frame = 1000;
}

// The slot hooks, which a detail-view provider's registration installs by itself; if it did not, install them here so
// the checks after the first still say what they mean.
bool slot_capture_armed() {
    g_slot_hook = nullptr;  // arm_slots keeps the last test's hooks when this one installed none
    g_frame_hook = nullptr;
    const bool by_registration = arm_slots();
    if (!by_registration) {
        ensure_installed(kListSlots);
        arm_slots();
    }
    return by_registration;
}

void detail_server_entity() {
    prime_detail_server();
    const KilnOwner o = fake::owner("mod:detail-server");
    LinesScript ls;
    ls.lines = {"line"};
    ViewSeen vs;
    CHECK(add_lines_instance(o, &ls) != 0 && add_values_instance(o, &vs) != 0 && arm_tooltip(),
          "detail server entity: an instance lines and an instance values provider register");
    CHECK(slot_capture_armed(),
          "detail server entity: registering an instance provider installs the slot capture (the proof table)");
    FakeSlot a;
    FakeSlotDesc* own = desc(&a, 0x5000, 0, 0xAA, 900);      // the local player's item with an entity
    FakeSlotDesc* stack = desc(&a, 0x5001, 0, 0xAC, 0);      // the local player's plain stack
    FakeSlotDesc* chest = desc(&a, 0x6000, 0, 0xBB, 950);    // an item in a chest
    FakeSlotDesc* other = desc(&a, 0x7000, 0, 0xCC, 960);    // an item of another holder
    FakeSlotDesc* nowhere = desc(&a, 0x8000, 0, 0xDD, 970);  // a page the play data has no model for
    const std::vector<FakeSlotDesc*> frame = {own, stack, chest, other, nowhere};

    // 1. the local player's item: every detail-view provider sees the server entity and flag 2
    publish_frame(frame);
    auto v = lines_saw(ls, 0x5000, 0, 0xAA, 1, 900);
    CHECK(ls.calls == 1 && v.server_entity == 900 && v.client_entity == 900 && v.flags == kProvenView,
          "local player: the lines provider sees ServerEntity = the client entity and flag 2 (flags %u, entity %u)",
          v.flags, v.server_entity);
    g_stats_draw = true;
    g_stat_in = 10.0f;
    vs.view = KilnUiItemView{};
    show_detail(0x5000, 0, 0xAA, 1, 900);
    g_stats_draw = false;
    CHECK(vs.calls >= 1 && vs.view.server_entity == 900 && vs.view.flags == kProvenView,
          "local player: the tooltip value provider sees the same (flags %u)", vs.view.flags);
    const auto window = read_details(o, 1);
    CHECK(window.ok == 1 && window.client_entity == 900 && window.view_flags == kProvenView &&
              lines_of(window) == std::vector<std::string>{"line"},
          "local player: Kiln's details window snapshot carries the same flags (%u) and the provider's lines",
          window.view_flags);

    // 2. an item that is not proven: another holder, a page without a model, a plain stack, one never drawn
    v = lines_saw(ls, 0x7000, 0, 0xCC, 1, 960);
    CHECK(ls.calls == 1 && v.server_entity == 0 && v.flags == kClientView,
          "another holder: ServerEntity stays None, flag 2 off, the client entity stays (flags %u)", v.flags);
    v = lines_saw(ls, 0x8000, 0, 0xDD, 1, 970);
    CHECK(ls.calls == 1 && v.server_entity == 0 && v.flags == kClientView, "no holder: ServerEntity None (flags %u)", v.flags);
    v = lines_saw(ls, 0x5001, 0, 0xAC, 5, 0);
    CHECK(ls.calls == 1 && v.server_entity == 0 && v.flags == (KUI_DETAIL_COPY | KUI_INVENTORY_SLOT),
          "plain stack: no entity of any kind (flags %u)", v.flags);
    v = lines_saw(ls, 0x5000, 3, 0xAA, 1, 977);
    CHECK(ls.calls == 1 && v.server_entity == 0 && v.flags == kClientView,
          "an entity the last frame did not draw: ServerEntity None (flags %u)", v.flags);
    v = lines_saw(ls, 0, 0, 0xAA, 0, 0);
    CHECK(ls.calls == 1 && v.server_entity == 0 && v.flags == (KUI_DETAIL_COPY | KUI_SYNTHETIC),
          "synthetic (a recipe): None, flag 16 only (flags %u)", v.flags);

    // 3. the table must be this item's: same entity on another page, or another item, is not proof
    v = lines_saw(ls, 0x6000, 0, 0xAA, 1, 900);
    CHECK(v.server_entity == 0 && v.flags == kClientView, "page mismatch: the entity drawn on another page is not proof");
    v = lines_saw(ls, 0x5000, 0, 0xAB, 1, 900);
    CHECK(v.server_entity == 0 && v.flags == kClientView, "item mismatch: the same entity with another item id is not proof");
    v = lines_saw(ls, 0, 0, 0xAA, 1, 900);  // no page in the view: the entity alone, drawn in a proven holder's slot
    CHECK(v.server_entity == 900 && v.flags == (KUI_DETAIL_COPY | KUI_CLIENT_ENTITY | KUI_SERVER_ENTITY),
          "no page in the view: the entity in a proven slot still proves it (flags %u)", v.flags);

    // 4. the open container
    fake::screen.hud_screen = 22;  // a storage chest, kiln.ui's target is its entity
    fake::target = 99;
    publish_frame(frame);
    v = lines_saw(ls, 0x6000, 0, 0xBB, 1, 950);
    CHECK(v.server_entity == 950 && v.flags == kProvenView, "open container: the chest's item has ServerEntity + flag 2 (flags %u)", v.flags);
    v = lines_saw(ls, 0x7000, 0, 0xCC, 1, 960);
    CHECK(v.server_entity == 0 && v.flags == kClientView, "open container: another holder's item is still None");
    v = lines_saw(ls, 0x5000, 0, 0xAA, 1, 900);
    CHECK(v.server_entity == 900, "open container: the local player's item stays proven beside it");
    fake::target = 123;  // kiln.ui names another container: fail closed
    publish_frame(frame);
    v = lines_saw(ls, 0x6000, 0, 0xBB, 1, 950);
    CHECK(v.server_entity == 0 && v.flags == kClientView, "container not kiln.ui's target: None");
    fake::target = 99;
    fake::screen.hud_screen = 9;  // no container screen at all
    publish_frame(frame);
    v = lines_saw(ls, 0x6000, 0, 0xBB, 1, 950);
    CHECK(v.server_entity == 0 && v.flags == kClientView, "no container screen: the chest's item is None");

    // 5. a table that is not the last completed frame's, or not this session's, proves nothing
    publish_frame(frame);
    fake::screen.frame += 5;  // frames went by without one the slot capture published
    v = lines_saw(ls, 0x5000, 0, 0xAA, 1, 900);
    CHECK(v.server_entity == 0 && v.flags == kClientView, "stale table (older than the last completed frame): None");
    publish_frame(frame);
    fake::client.session = 6;
    v = lines_saw(ls, 0x5000, 0, 0xAA, 1, 900);
    CHECK(v.server_entity == 0 && v.flags == kClientView, "another client session than the table's: None");
    fake::client.session = 5;
    publish_frame({});  // the inventory is closed: the last frame drew no slot
    v = lines_saw(ls, 0x5000, 0, 0xAA, 1, 900);
    CHECK(v.server_entity == 0 && v.flags == kClientView, "the last frame did not draw the item: None");
    publish_frame(frame);
    fake::screen.size = 0;  // kiln.ui's screen is not there: no frame to compare
    v = lines_saw(ls, 0x5000, 0, 0xAA, 1, 900);
    CHECK(v.server_entity == 0 && v.flags == kClientView, "no kiln.ui screen: None");
    fake::screen.size = sizeof fake::screen;

    // 6. one entity drawn in two places with different holders: ambiguous, the page decides or it is None
    FakeSlotDesc* twin = desc(&a, 0x7000, 1, 0xAA, 900);
    publish_frame({own, twin});
    v = lines_saw(ls, 0, 0, 0xAA, 1, 900);
    CHECK(v.server_entity == 0, "one entity under a proven and an unproven holder, no page in the view: None");
    v = lines_saw(ls, 0x5000, 0, 0xAA, 1, 900);
    CHECK(v.server_entity == 900, "the view's page picks the proven slot of that entity");
}

void detail_server_entity_without_capture() {
    // the slot row is off: the registration still works, ServerEntity stays None
    prime_detail_server();
    fake::rows.erase("ui.slots.inspect");
    const KilnOwner o = fake::owner("mod:detail-no-slots");
    LinesScript ls;
    ls.lines = {"line"};
    g_slot_hook = nullptr;
    g_frame_hook = nullptr;
    CHECK(add_lines_instance(o, &ls) != 0 && arm_tooltip() && !arm_slots(),
          "no slot row: the instance lines provider registers, the slot capture is not installed");
    show_detail(0x5000, 0, 0xAA, 1, 900);
    CHECK(ls.calls == 1 && ls.view.server_entity == 0 && ls.view.flags == kClientView,
          "no slot row: ServerEntity None, flag 2 off (flags %u)", ls.view.flags);
    // the slot hooks cannot be installed on this build: same
    prime_detail_server();
    fake::symbols.erase("ui/ItemSlot");
    const KilnOwner p = fake::owner("mod:detail-bad-slots");
    ViewSeen vp;
    CHECK(add_values_instance(p, &vp) != 0 && arm_tooltip(), "unresolved slot hooks: the instance values provider still registers");
    g_stats_draw = true;
    show_detail(0x5000, 0, 0xAA, 1, 900);
    g_stats_draw = false;
    CHECK(vp.calls >= 1 && vp.view.server_entity == 0 && vp.view.flags == kClientView,
          "unresolved slot hooks: ServerEntity None (flags %u)", vp.view.flags);
}

// A provider that did not ask costs nothing and is told nothing (the default of every provider that existed before the
// opt-in): no registration of a detail view installs the slot capture, and when another feature has installed it, the
// type-only providers still see the server entity clear.
void detail_server_entity_type_only() {
    prime_detail_server();
    const KilnOwner o = fake::owner("mod:detail-type-only");
    LinesScript plain, native_plain;
    plain.lines = {"plain"};
    native_plain.lines = {"native"};
    ViewSeen vs;
    Seen bar, bar0, slot;
    StyledScript styled;
    styled.lines = {{"styled", 0}};
    CHECK(add_lines(o, 0, &plain) != 0 && add_lines_instance(o, &native_plain, 0) != 0 && add_values_type_only(o, &vs) != 0 &&
              add_values_instance(o, &vs, 0) != 0 && add_value(o, KUI_DETAIL, 0, &observe, &bar) != 0 &&
              add_bar_flags(o, &bar0, KUI_DETAIL, 0) != 0 && add_styled(o, &styled) != 0 && arm_tooltip(),
          "type-only: lines, native lines (in-game), values, values with flags 0, detail bars (subscribe, subscribe_flags 0) "
          "and styled lines register");
    // the hotbar's slot bars run in every frame: a slot bar (subscribe, or subscribe_flags with flags 0) brings nothing in
    CHECK(add_value(o, KUI_SLOT, 0, &observe, &slot) != 0 && add_bar_flags(o, &slot, KUI_SLOT, 0) != 0,
          "type-only: slot bar providers register");
    CHECK(slot_hooks_installed() == 0 && !arm_slots(),
          "type-only: no registration of a detail view or a bar installs the slot capture (%zu hooks)", slot_hooks_installed());

    // another feature (a slot subscriber, a mod's slot marks) brings the capture in: the type-only providers still see none
    g_slot_hook = nullptr;
    g_frame_hook = nullptr;
    ensure_installed(kListSlots);
    CHECK(arm_slots(), "type-only: a slot feature installs the capture");
    FakeSlot a;
    FakeSlotDesc* own = desc(&a, 0x5000, 0, 0xAA, 900);
    publish_frame({own});
    auto v = lines_saw(plain, 0x5000, 0, 0xAA, 1, 900);
    CHECK(plain.calls == 1 && v.server_entity == 0 && v.flags == kClientView,
          "type-only: a tooltip lines provider sees ServerEntity None, flag 2 off (flags %u, entity %u)", v.flags, v.server_entity);
    CHECK(native_plain.calls == 1 && native_plain.view.server_entity == 0 && native_plain.view.flags == kClientView,
          "type-only: a native lines provider without the flag sees the same (flags %u)", native_plain.view.flags);
    g_stats_draw = true;
    g_stat_in = 10.0f;
    vs.view = KilnUiItemView{};
    vs.calls = 0;
    show_detail(0x5000, 0, 0xAA, 1, 900);
    g_stats_draw = false;
    CHECK(vs.calls >= 2 && vs.view.server_entity == 0 && vs.view.flags == kClientView,
          "type-only: tooltip values providers (tooltip_values and flags 0) see ServerEntity None (flags %u)", vs.view.flags);
    bar0.view = KilnUiItemView{};
    draw_detail_bar(bar);
    CHECK(bar.calls >= 1 && bar.view.server_entity == 0 && !(bar.view.flags & KUI_SERVER_ENTITY),
          "type-only: the detail bar provider sees ServerEntity None (flags %u)", bar.view.flags);
    CHECK(bar0.calls >= 1 && bar0.view.server_entity == 0 && !(bar0.view.flags & KUI_SERVER_ENTITY),
          "type-only: so does one of subscribe_flags with flags 0 (flags %u)", bar0.view.flags);
    const auto window = read_details(o, 1);
    CHECK(window.ok == 1 && window.client_entity == 900 && window.view_flags == kClientView,
          "type-only: Kiln's details window snapshot carries no server entity either (flags %u)", window.view_flags);
}

// One occurrence, providers that asked and providers that did not: each is given its own view.
void detail_server_entity_per_provider() {
    prime_detail_server();
    const KilnOwner o = fake::owner("mod:detail-mixed");
    LinesScript wants, wants_native, plain;
    wants.lines = {"wants"};
    wants_native.lines = {"native"};
    plain.lines = {"plain"};
    ViewSeen vwants, vplain;
    Seen bar, bar_wants, bar_after;
    CHECK(add_lines(o, 0, &plain) != 0 && add_lines_instance(o, &wants) != 0 &&
              add_lines_instance(o, &wants_native, KUI_LINES_SERVER_ENTITY | KUI_LINES_IN_GAME_TOOLTIP) != 0 &&
              add_values_type_only(o, &vplain) != 0 && add_values_instance(o, &vwants) != 0 &&
              add_value(o, KUI_DETAIL, 0, &observe, &bar) != 0 && add_bar_flags(o, &bar_wants) != 0 &&
              add_value(o, KUI_DETAIL, 0, &observe, &bar_after) != 0 && arm_tooltip(),
          "per provider: providers that asked and providers that did not register together");
    CHECK(slot_capture_armed(), "per provider: the providers that asked installed the capture");
    FakeSlot a;
    publish_frame({desc(&a, 0x5000, 0, 0xAA, 900)});
    auto v = lines_saw(wants, 0x5000, 0, 0xAA, 1, 900);
    CHECK(wants.calls == 1 && v.server_entity == 900 && v.flags == kProvenView, "per provider: the lines provider that asked sees the entity (flags %u)", v.flags);
    CHECK(wants_native.calls == 1 && wants_native.view.server_entity == 900 && wants_native.view.flags == kProvenView,
          "per provider: so does a native lines provider with both flags (flags %u)", wants_native.view.flags);
    CHECK(plain.calls == 1 && plain.view.server_entity == 0 && plain.view.flags == kClientView,
          "per provider: the lines provider that did not ask sees None beside them (flags %u)", plain.view.flags);
    g_stats_draw = true;
    g_stat_in = 10.0f;
    vwants.view = vplain.view = KilnUiItemView{};
    show_detail(0x5000, 0, 0xAA, 1, 900);
    g_stats_draw = false;
    CHECK(vwants.view.server_entity == 900 && vwants.view.flags == kProvenView, "per provider: the values provider that asked sees the entity (flags %u)",
          vwants.view.flags);
    CHECK(vplain.view.server_entity == 0 && vplain.view.flags == kClientView, "per provider: the values provider that did not ask sees None (flags %u)",
          vplain.view.flags);
    bar_wants.view = bar_after.view = KilnUiItemView{};
    bar_wants.calls = bar_after.calls = 0;
    draw_detail_bar(bar);
    CHECK(bar_wants.calls == 1 && bar_wants.view.server_entity == 900 && bar_wants.view.flags == kProvenView,
          "per provider: the detail bar provider that asked (subscribe_flags) sees the entity (flags %u)", bar_wants.view.flags);
    CHECK(bar.calls == 1 && bar.view.server_entity == 0 && bar.view.flags == kClientView && bar_after.calls == 1 &&
              bar_after.view.server_entity == 0 && bar_after.view.flags == kClientView,
          "per provider: the detail bar providers that did not ask, before and after it, see None (flags %u, %u)",
          bar.view.flags, bar_after.view.flags);
    const auto window = read_details(o, 1);
    CHECK(window.ok == 1 && window.view_flags == kProvenView, "per provider: Kiln's details window snapshot carries it while a provider asked (flags %u)",
          window.view_flags);
}

void detail_server_flags() {
    prime_detail_server();
    static_assert(offsetof(KilnUiValuesApi, gemforge_linked_stock) == 152 && offsetof(KilnUiValuesApi, tooltip_values_flags) == 160 &&
                  offsetof(KilnUiValuesApi, subscribe_flags) == 168 && sizeof(KilnUiValuesApi) >= 176);  // tooltip_perks follows
    const KilnOwner o = fake::owner("mod:detail-flags");
    LinesScript ls;
    ls.lines = {"line"};
    ViewSeen vs;
    auto r = reg_record();
    CHECK(T()->header.size == sizeof(KilnUiValuesApi) && T()->tooltip_values_flags, "flags: the table's size covers tooltip_values_flags");
    CHECK(T()->tooltip_lines_native(o, 0, 4, &lines_provider, &ls, &r) == KILN_ERR_INVALID_ARGUMENT && !r.ok,
          "flags: an unknown lines flag bit -> INVALID_ARGUMENT");
    r = reg_record();
    CHECK(T()->tooltip_values_flags(o, 0, 2, &scale_view_provider, &vs, &r) == KILN_ERR_INVALID_ARGUMENT && !r.ok,
          "flags: an unknown values flag bit -> INVALID_ARGUMENT");
    r = reg_record();
    CHECK(T()->tooltip_values_flags(0, 0, KUI_VALUES_SERVER_ENTITY, &scale_view_provider, &vs, &r) == KILN_ERR_INVALID_ARGUMENT &&
              T()->tooltip_values_flags(o, 0, KUI_VALUES_SERVER_ENTITY, nullptr, &vs, &r) == KILN_ERR_INVALID_ARGUMENT &&
              T()->tooltip_values_flags(o, 0, KUI_VALUES_SERVER_ENTITY, &scale_view_provider, &vs, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "flags: owner 0, no callback or no result record -> INVALID_ARGUMENT");
    CHECK(slot_hooks_installed() == 0, "flags: refused registrations install nothing");
    r = reg_record();
    CHECK(T()->tooltip_values_flags(o, 0, KUI_VALUES_SERVER_ENTITY, &scale_view_provider, &vs, &r) == KILN_OK && r.ok && r.handle &&
              T()->unsubscribe(r.handle) == KILN_OK,
          "flags: a values registration with the flag returns a handle that unsubscribe takes");
}

// subscribe_flags (kiln#249): KUI_BAR_SERVER_ENTITY is the detail bar's; a refused registration installs nothing, the
// first detail bar that asks installs the capture.
void detail_server_bar_flags() {
    prime_detail_server();
    const KilnOwner o = fake::owner("mod:detail-bar-flags");
    Seen s;
    auto r = reg_record();
    CHECK(T()->header.size == sizeof(KilnUiValuesApi) && T()->subscribe_flags, "bar flags: the table's size covers subscribe_flags");
    CHECK(T()->subscribe_flags(o, KUI_DETAIL, 0, 2, &observe, &s, &r) == KILN_ERR_INVALID_ARGUMENT && !r.ok,
          "bar flags: an unknown flag bit -> INVALID_ARGUMENT");
    bool other_kinds = true;
    for (uint32_t kind : {uint32_t{KUI_SLOT}, uint32_t{KUI_HELD}, uint32_t{KUI_HEALTH}, uint32_t{KUI_STAMINA}, uint32_t{KUI_MANA}}) {
        r = reg_record();
        other_kinds = other_kinds && T()->subscribe_flags(o, kind, 0, KUI_BAR_SERVER_ENTITY, &observe, &s, &r) == KILN_ERR_INVALID_ARGUMENT && !r.ok;
    }
    CHECK(other_kinds, "bar flags: KUI_BAR_SERVER_ENTITY on a slot, held or HUD provider -> INVALID_ARGUMENT");
    r = reg_record();
    CHECK(T()->subscribe_flags(0, KUI_DETAIL, 0, KUI_BAR_SERVER_ENTITY, &observe, &s, &r) == KILN_ERR_INVALID_ARGUMENT &&
              T()->subscribe_flags(o, KUI_DETAIL, 0, KUI_BAR_SERVER_ENTITY, nullptr, &s, &r) == KILN_ERR_INVALID_ARGUMENT &&
              T()->subscribe_flags(o, KUI_DETAIL, 0, KUI_BAR_SERVER_ENTITY, &observe, &s, nullptr) == KILN_ERR_INVALID_ARGUMENT &&
              T()->subscribe_flags(o, kValueKinds, 0, 0, &observe, &s, &r) == KILN_ERR_INVALID_ARGUMENT &&
              T()->subscribe_flags(o, KUI_HEALTH, 0xAA, 0, &observe, &s, &r) == KILN_ERR_INVALID_ARGUMENT,
          "bar flags: owner 0, no callback, no result record, an unknown kind or a HUD item -> INVALID_ARGUMENT");
    CHECK(slot_hooks_installed() == 0, "bar flags: refused registrations install nothing");
    r = reg_record();
    CHECK(T()->subscribe_flags(o, KUI_DETAIL, 0xAA, KUI_BAR_SERVER_ENTITY, &observe, &s, &r) == KILN_OK && r.ok && r.handle,
          "bar flags: a detail bar registration with the flag returns a handle");
    CHECK(slot_capture_armed(), "bar flags: the first detail bar that asks installs the slot capture");
    CHECK(T()->unsubscribe(r.handle) == KILN_OK, "bar flags: unsubscribe takes its handle");
}

void detail_server_tests() {
    detail_server_entity();
    detail_server_entity_without_capture();
    detail_server_entity_type_only();
    detail_server_entity_per_provider();
    detail_server_flags();
    detail_server_bar_flags();
}
