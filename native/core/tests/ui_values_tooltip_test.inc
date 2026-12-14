// SPDX-License-Identifier: MIT
// S7 (included by ui_values_test.cpp): native tooltip lines in the game's item detail view (ui.tooltip.lines), the power
// and armour scale (ui.tooltip.values) and the tooltip probe, against a fake UI bundle and a scripted ItemDetail that
// reaches H2 (between the stats and the description) and H1 (the scrolled content's end), and computes its numbers as
// the client does: from the record's damage, the power formula and the armour add.

struct alignas(16) TooltipMem {
    uint8_t app[0x100];
    uint8_t bundle[0x11000];
    uintptr_t ui_app;
    uint8_t record[0x200];
    uint8_t frame[0x2000];  // ItemDetail's frame (rbp-relative reads of the probe)
    uint32_t mode;
};
TooltipMem* g_tm = new TooltipMem;

struct Drawn {
    std::string text;
    TextDraw d;
};
std::vector<Drawn> g_drawn;
bool g_draw_fault = false;
bool g_key = false;
std::set<std::string> g_open_features;
std::vector<std::string> g_order;  // "H2:<text>" / "H1:<text>" in draw order

bool fake_draw(const TextDraw* d, uintptr_t* node) {
    if (g_draw_fault) return false;
    g_drawn.push_back({std::string(d->text, d->text_len), *d});
    *node = 0x7000 + g_drawn.size();
    return true;
}

constexpr uint64_t kPal[] = {0x1111111111111111ull, 0x2222222222222222ull, 0x3333333333333333ull,
                             0x4444444444444444ull, 0x5555555555555555ull, 0x6666666666666666ull, 0x7777777777777777ull};

void prime_tooltip(bool with_h2 = true) {
    prime_lines();
    std::memset(g_tm, 0, sizeof *g_tm);
    g_tm->ui_app = addr(g_tm->app);
    put(g_tm->app, 0xc8, addr(g_tm->bundle));
    for (int i = 0; i < 7; ++i) put(g_tm->bundle, 0xd5ec + 8 * i, kPal[i]);  // other, common..legendary, unique
    put(g_tm->bundle, 0xd648, uint64_t{0xAAAAAAAAAAAAAAAAull});
    put(g_tm->bundle, 0xd658, uint64_t{0xBBBBBBBBBBBBBBBBull});
    put(g_tm->bundle, 0x10b9c, 0.75f);
    put(g_tm->record, 0xbc, uint32_t{0});
    g_tm->mode = 0;
    put(g_tm->record, 0x170, addr(&g_tm->mode));
    put(g_tm->record, 0x2d, uint8_t{3});
    put(g_tm->record, 0x2e, uint8_t{1});
    fake::symbols["ui/UiApp"] = addr(&g_tm->ui_app);
    fake::symbols["ui/DetailContentEnd"] = 0x140c11fa0ull;
    if (with_h2) fake::symbols["ui/DetailAfterStats"] = 0x140c1193eull;
    fake::symbols["ui/DetailStatsBlockCall"] = 0x140c11924ull;
    fake::symbols["ui/StatValueDraw"] = 0x140c2ddd0ull;
    fake::symbols["ui/DetailPower"] = 0x140e98800ull;
    fake::symbols["ui/DetailArmorAdd"] = 0x140e8ee40ull;
    fake::symbols["ui/DetailStatsModel"] = 0x140c110d5ull;
    fake::symbols["ui/DetailHeaderModel"] = 0x140c10f30ull;
    fake::symbols["ui/NativeTextLine"] = 0x140b1da10ull;
    fake::symbols["ui/NativeTextLineBody"] = 0x140b1da2cull;  // item-detail capture's mid hook (entry + 0x1c)
    fake::symbols["ui/NativeTextDraw"] = 0x140b25160ull;
    fake::symbols["ui/UiNodeAlign"] = 0x1411ced70ull;
    fake::symbols["ui/UiNodeSize"] = 0x1411cf360ull;
    fake::symbols["ui/UiNodeRect"] = 0x1411b67d0ull;
    for (const auto& [k, v] : std::map<std::string, int64_t>{
             {"ui/ui.config", 0xc8},         {"ui/tt.descText", 0x570},     {"ui/tt.descStyle", 0x10c6c},
             {"ui/tt.descNode", 0x578},      {"ui/tt.descShown", 0x5ad},    {"ui/tt.descAlign", 0x5a8},
             {"ui/tt.descWrap", 0x5ae},      {"ui/tt.colorText", 0x3a0},    {"ui/tt.colorBits", 0x474},
             {"ui/tt.colorFlags", 0x430},    {"ui/tt.colorValue", 0x450},   {"ui/tt.colorFlags2", 0x432},
             {"ui/tt.smallSize", 0x10b9c},   {"ui/tt.smallFlags", 0x2e0},   {"ui/tt.smallField", 0x2cc},
             {"ui/tt.palette", 0xd5ec},      {"ui/tt.palUnique", 0x30},     {"ui/tt.palLegendary", 0x28},
             {"ui/tt.palEpic", 0x20},        {"ui/tt.palRare", 0x18},       {"ui/tt.palUncommon", 0x10},
             {"ui/tt.palCommon", 0x8},       {"ui/tt.buffPositive", 0xd648}, {"ui/tt.buffNegative", 0xd658},
             {"ui/detail.contentScope", 0x40}, {"ui/detail.scrollScope", 0x1048}, {"ui/detail.mode", 0x170},
             {"ui/detail.compact", 0xbc},    {"ui/detail.available", 0x2d}, {"ui/detail.unlocked", 0x2e},
             {"ui/text.lastDword", 0x140},   {"ui/frame.lastByte", 0x22},   {"ui/view.damage", 0x28},
             {"ui/armor.isSet", 0x24}})
        fake::constants[k] = v;
    g_drawn.clear();
    g_order.clear();
    g_draw_fault = false;
    g_key = false;
    g_open_features = {"ui.tooltip.lines", "ui.tooltip.values"};
    Env& e = env();
    e.draw_text = &fake_draw;
    e.node_rect = [](uintptr_t, uintptr_t node, float out[4]) {
        out[0] = 1, out[1] = 2, out[2] = 300, out[3] = static_cast<float>(node & 0xff);
        return true;
    };
    e.key_down = [](uint32_t vk) { return g_key && vk == 0x72; };
    e.thread_id = []() -> uint32_t { return 4242; };
    e.feature_open = [](const char* n) { return g_open_features.count(n) != 0; };
    e.call_scale = [](KilnUiScaleFn fn, const KilnUiProviderContext* c, const KilnUiItemView* v, float* s, void* user,
                      KilnResult* rc) {
        try {
            *rc = fn(c, v, s, user);
            return true;
        } catch (...) {
            return false;
        }
    };
}

// ItemDetail as the client runs it: mode == 0 && compact == 0 reaches H2 (if hooked) then H1; compact != 0 skips
// H2 and H1 and reaches DetailLinesAppend with r15 zeroed (ui/ItemDetail 0xc1d38b..0xc1e125).
std::vector<float> g_stat_values;  // what the game's StatValueDraw got
void game_stat_value(const void*, float v) { g_stat_values.push_back(v); }
float g_stat_in = 0;
bool g_stats_draw = false;

// The numbers' sources (docs/re/game-ui.md "Tooltip values"): with g_values_game the scripted ItemDetail (any compact
// but 4, as the stats block runs in the full view and in the chest's hover popup) reads the record's damage, calls the
// power formula once (the upgrade preview / a perk share's base) and the armour add once (nine values from
// g_armor_start), each through Kiln's raw hooks, and records what it got; g_values_thread makes it call the power
// formula on another thread too (a job worker inside the same frame).
using GamePowerFn = uint32_t (*)(float, float, uint32_t, const void*);
using GameArmorFn = void (*)(int32_t*, const float*, uint32_t, const void*);
uint32_t g_game_power = 0;                 // what the game's power formula returns
int32_t g_game_armor[9] = {};              // what the game's armour add adds to each value
int32_t g_armor_start[9] = {};             // the values before the add
uint32_t g_show_damage = 0;                // show() puts it at the record's damage (+0x28)
bool g_values_game = false, g_values_thread = false;
// g_piece_adds (non-empty): the armour block's piece as the client builds it (0xb52d30), each add's first value: the base
// armour, then each unlocked perk into the same zeroed values; then a perk row's own number (0xb3f2b0) in fresh values
// and, in the piece's values zeroed again, the last perk's alone (the game reusing a stack array for the next row)
std::vector<int32_t> g_piece_adds;
bool g_values_drop_offset = false;  // game_numbers clears the resolved damage offset mid-view (the exit must not need it)
struct SeenNumbers {
    uint32_t damage = 0, power = 0, thread_power = 0;
    int32_t armor[9] = {};
    int32_t piece = 0, row = 0, reused = 0;
};
std::vector<SeenNumbers> g_seen;
uint32_t game_power(float, float, uint32_t, const void*) { return g_game_power; }
void game_armor_add(int32_t* v, const float*, uint32_t, const void*) {
    for (int i = 0; i < 9; ++i) v[i] += g_game_armor[i];
}
void* raw_fn(const char* label) {
    for (const auto& w : fake::raws)
        if (w.label == label) return w.fn;
    return nullptr;
}
uint32_t call_power() {  // the power formula as the game calls it: through Kiln's hook when there is one
    auto fn = reinterpret_cast<GamePowerFn>(raw_fn("ui.tooltip/DetailPower"));
    return fn ? fn(1.0f, 1.0f, 3, nullptr) : game_power(1.0f, 1.0f, 3, nullptr);
}
void call_armor(int32_t* v) {
    auto fn = reinterpret_cast<GameArmorFn>(raw_fn("ui.tooltip/DetailArmorAdd"));
    static const float shares[9] = {};
    (fn ? fn : &game_armor_add)(v, shares, 3, nullptr);
}
void game_numbers(const uint8_t* rec) {
    SeenNumbers n;
    std::memcpy(&n.damage, rec + 0x28, 4);
    n.power = call_power();
    std::memcpy(n.armor, g_armor_start, sizeof n.armor);
    call_armor(n.armor);
    if (!g_piece_adds.empty()) {
        int32_t keep[9];
        std::memcpy(keep, g_game_armor, sizeof keep);
        int32_t piece[9] = {}, row[9] = {};
        for (int32_t a : g_piece_adds) {
            g_game_armor[0] = a;
            call_armor(piece);
        }
        n.piece = piece[0];
        call_armor(row);  // the last perk's row
        n.row = row[0];
        std::memset(piece, 0, sizeof piece);
        call_armor(piece);
        n.reused = piece[0];
        std::memcpy(g_game_armor, keep, sizeof keep);
    }
    if (g_values_thread) std::thread([&n] { n.thread_power = call_power(); }).join();
    if (g_values_drop_offset) tt::g_view_damage.store(-1, std::memory_order_relaxed);
    g_seen.push_back(n);
}
uint8_t* g_nested_tooltip_record = nullptr;
bool g_nested_tooltip_active = false;
// The stats builder's walks over the type's perk ids (ui_values_perks_test.inc): ItemDetail builds its stats model before
// the compact-4 exit (ui/DetailStatsBuild at 0xc1d27c, the exit at 0xc1d293 on 27234833).
void (*g_detail_stats)(const uint8_t* rec) = nullptr;
void tooltip_game_detail(void* detail, uint8_t) {
    const uint8_t* rec = (detail && g_nested_tooltip_active) ? static_cast<const uint8_t*>(detail) : g_tm->record;
    if (g_nested_tooltip_record) {
        uint8_t* inner = g_nested_tooltip_record;
        g_nested_tooltip_record = nullptr;
        const bool was = g_nested_tooltip_active;
        g_nested_tooltip_active = true;
        g_detail_hook(inner, 0);
        g_nested_tooltip_active = was;
    }
    KilnRegisters r{};
    r.rbp = addr(g_tm->frame);
    r.r15 = 0x1234;  // an ItemInfo
    uint32_t compact = 0;
    std::memcpy(&compact, rec + 0xbc, 4);
    uintptr_t mode_ptr = 0;
    std::memcpy(&mode_ptr, rec + 0x170, sizeof mode_ptr);
    const uint32_t mode = mode_ptr ? *reinterpret_cast<const uint32_t*>(mode_ptr) : 0;
    if (g_detail_stats) g_detail_stats(rec);
    if (compact == 4) return;
    if (g_values_game) game_numbers(rec);
    if (mode == 0 && compact == 0) {
        if (g_stats_draw) {
            for (const auto& m : fake::mids)
                if (m.label == "ui.tooltip/DetailStatsBlockCall") m.fn(&r, nullptr);
            for (const auto& w : fake::raws)
                if (w.label == "ui.tooltip/StatValueDraw")
                    reinterpret_cast<void (*)(const void*, float)>(w.fn)(nullptr, g_stat_in);
        }
        for (const auto& m : fake::mids)
            if (m.target == 0x140c1193eull) {
                const size_t before = g_drawn.size();
                m.fn(&r, nullptr);
                for (size_t i = before; i < g_drawn.size(); ++i) g_order.push_back("H2:" + g_drawn[i].text);
            }
        if (g_stats_draw)  // a number drawn after the stats block (the block has other callers): never scaled
            for (const auto& w : fake::raws)
                if (w.label == "ui.tooltip/StatValueDraw")
                    reinterpret_cast<void (*)(const void*, float)>(w.fn)(nullptr, g_stat_in);
        if (KilnMidFn fn = mid_at("ui.tooltip/DetailContentEnd")) {
            const size_t before = g_drawn.size();
            fn(&r, nullptr);
            for (size_t i = before; i < g_drawn.size(); ++i) g_order.push_back("H1:" + g_drawn[i].text);
        }
    }
    r.r15 = 0;  // ItemDetail clears r15 (xor r15d, r15d at 0xc1e11c) right before DetailLinesAppend
    for (const auto& m : fake::mids)
        if (m.target == 0x140c1216eull) {
            const size_t before = g_drawn.size();
            m.fn(&r, nullptr);
            for (size_t i = before; i < g_drawn.size(); ++i) g_order.push_back("Append:" + g_drawn[i].text);
        }
}

bool arm_tooltip() {
    bool ok = false;
    for (const auto& r : fake::raws) {
        if (r.label == "ui.values/ItemDetail") {
            g_detail_hook = reinterpret_cast<DetailHookFn>(r.fn);
            *r.original = reinterpret_cast<void*>(&tooltip_game_detail);
            ok = true;
        }
        if (r.label == "ui.tooltip/StatValueDraw") *r.original = reinterpret_cast<void*>(&game_stat_value);
        if (r.label == "ui.tooltip/DetailPower") *r.original = reinterpret_cast<void*>(&game_power);
        if (r.label == "ui.tooltip/DetailArmorAdd") *r.original = reinterpret_cast<void*>(&game_armor_add);
    }
    return ok;
}

void show(uint32_t item = 0xAA) {
    fill_view_bytes(g_tm->record, 0x5000, 2, item, 1, 900, 0, 0);
    put(g_tm->record, 0x28, g_show_damage);  // the view's damage (ViewFill's power)
    put(g_tm->record, 0x2d, uint8_t{3});  // PerkContainerNew's copy: 3 available, 1 unlocked
    put(g_tm->record, 0x2e, uint8_t{1});
    g_detail_hook(g_tm->record, 0);
}
// The probe key: pressed while one detail shows, released while the next shows; then a clean slate to look at.
void press(int times = 1) {
    for (int i = 0; i < times; ++i) {
        g_key = true;
        show();
        g_key = false;
        show();
    }
    g_drawn.clear();
    g_order.clear();
}
size_t mids_labelled(const char* part) {
    size_t n = 0;
    for (const auto& m : fake::mids) n += m.label.find(part) != std::string::npos;
    return n;
}

void tooltip_probe_installs() {
    prime_tooltip();
    CHECK(probe_key_of("") == 0x72 && probe_key_of("F3") == 0x72 && probe_key_of("f12") == 0x7b &&
              probe_key_of("F24") == 0x87 && probe_key_of("y") == 'Y' && probe_key_of("F25") == 0 &&
              probe_key_of("Insert") == 0,
          "probe: the key is F1..F24 or a letter (default F3)");
    CHECK(!probe_start(fake::owner("kiln.ui.values"), "Insert") && !tooltip_probe_on() && fake::raws.empty(),
          "probe: an unknown key leaves the probe off and hooks nothing");
    prime_tooltip();
    const bool on = probe_start(fake::owner("kiln.ui.values"), "");
    CHECK(on && tooltip_probe_on() && tooltip_lines_on() && tooltip_values_on() && arm_tooltip(),
          "probe: on, with native lines and values (features open)");
    CHECK(mid_at("ui.tooltip/DetailContentEnd") && mids_labelled("ui.tooltip/DetailAfterStats") == 1 &&
              mids_labelled("ui.tooltip/DetailStatsBlockCall") == 0 && mids_labelled("ui.tooltip/DetailStatsBlockEnd") == 0 &&
              mids_labelled("probe.DetailStatsModel") == 1 && mids_labelled("probe.DetailHeaderModel") == 1 &&
              raw_fn("ui.tooltip/DetailPower") && raw_fn("ui.tooltip/DetailArmorAdd") && !raw_fn("ui.tooltip/StatValueDraw"),
          "probe: H1, H2, H3 and H5 are hooked once each, the values' power formula and armour add; the stats window "
          "and its number draw are not (%zu mids)", fake::mids.size());
    CHECK(fake::logged("tooltip-probe: on (key F3") == 1, "probe: one kiln.log line says it is on and how");
    show();
    CHECK(g_drawn.empty() && fake::logged("tooltip-probe: DETAIL mode=0 compact=0 item=170 pide=900 lvl=3 rar=2 perks=3/1") == 1 &&
              fake::logged("tooltip-probe: SITE H1 tid=4242 r15=info") == 1 && fake::logged("tooltip-probe: SITE H2") == 1,
          "probe: phase off draws nothing; DETAIL and SITE lines name the record and the thread");
    show();
    CHECK(fake::logged("tooltip-probe: DETAIL") == 1 && fake::logged("tooltip-probe: SITE H1") == 1,
          "probe: an unchanged detail is not logged again");
    // held or off features: no native install, the probe still logs
    prime_tooltip();
    g_open_features.clear();
    CHECK(probe_start(fake::owner("kiln.ui.values"), "F3") && !tooltip_lines_on() && !tooltip_values_on() &&
              !mid_at("ui.tooltip/DetailContentEnd") && fake::logged("no native tooltip lines: the capability is off or held") == 1,
          "probe: a held ui.tooltip.lines installs no native site and says why");
    // Continue anyway permits the core to run, not private UI hooks on an unverified image. The diagnostic
    // probe used to bypass both native installers' layout check by installing ItemDetail and H3/H5 directly.
    prime_tooltip();
    fake::layout_supported = false;
    CHECK(!probe_start(fake::owner("kiln.ui.values"), "F3") && !tooltip_probe_on() &&
              fake::raws.empty() && fake::mids.empty(),
          "probe: an unverified-but-allowed build installs no private UI hooks");
}

void tooltip_probe_lines() {
    prime_tooltip();
    probe_start(fake::owner("kiln.ui.values"), "F3");
    arm_tooltip();
    press();  // -> short
    show();
    CHECK(fake::logged("tooltip-probe: PHASE short") == 1 && g_drawn.size() == 1 &&
              g_drawn[0].text == "Kiln probe: one short line" && g_order == (std::vector<std::string>{"H1:Kiln probe: one short line"}),
          "lines: the key steps to the short phase; its line is drawn once, at the content's end (H1)");
    const TextDraw& d = g_drawn[0].d;
    CHECK(d.line_fn == 0x140b1da10ull && d.draw_fn == 0x140b25160ull && d.align_fn == 0x1411ced70ull &&
              d.size_fn == 0x1411cf360ull && d.style == addr(g_tm->bundle) + 0x10c6c && d.align == 0x101,
          "recipe: the description's text, draw, align and size functions, its style in the bundle, alignment 0x101 with an ItemInfo");
    CHECK(d.node == 8 && d.shown == 0x3d && d.align_field == 0x38 && d.wrap == 0x3e && d.flags == 0x90 && d.flags2 == 0x92 &&
              d.color == 0xb0 && d.bits == 0xd4 && d.size_field == 0x7c && !d.colored && !d.small,
          "recipe: text object fields from the captures (node +8, shown +0x3d, align +0x38, wrap +0x3e, flags +0x90, colour +0xb0, size +0x7c)");
    CHECK(d.text_fnv == text::fnv64(d.text, d.text_len), "recipe: the game's string view carries the FNV-1a of the bytes");
    press();  // -> 16 lines
    show();
    CHECK(g_drawn.size() == 16 && g_drawn.back().text == "Kiln probe line 16 of 16 (the last)", "lines: 16 lines in one occurrence");
    press(2);  // long english, long german
    show();
    CHECK(g_drawn.size() == 1 && g_drawn[0].text.find("ß") != std::string::npos, "lines: the long German line keeps its UTF-8");
    press();  // colours
    show();
    std::map<std::string, TextDraw> by;
    for (const auto& x : g_drawn) by[x.text.substr(0, 8)] = x.d;
    CHECK(g_drawn.size() == 13 && !by["Default "].colored && by["Positive"].colored && by["Positive"].color_value == kPal[2] &&
              !by["Negative"].colored && by["Common"].color_value == kPal[1] && by["Uncommon"].color_value == kPal[2] &&
              by["Rare"].color_value == kPal[3] && by["Epic"].color_value == kPal[4] && by["Legendar"].color_value == kPal[5] &&
              by["Unique"].color_value == kPal[6] && by["Muted (t"].color_value == kPal[0],
          "colours: the header's palette entries (Positive = Uncommon, Negative = the default colour until Q6, Muted = the no-rarity entry)");
    CHECK(by["Small te"].small && by["Small te"].small_size == 0.75f && !by["Small te"].colored &&
              by["Buff pos"].color_value == 0xAAAAAAAAAAAAAAAAull && by["Buff neg"].color_value == 0xBBBBBBBBBBBBBBBBull,
          "colours: small text takes the bundle's small size; the probe's two buff tints are raw bundle entries");
    press();  // after-stats
    show();
    CHECK(g_order == (std::vector<std::string>{"H2:Kiln probe: between the stats and the description (AfterStats)",
                                                "H1:Kiln probe: after the last vanilla line (End)"}),
          "places: an AfterStats line at H2, an End line at H1");
    CHECK(fake::logged("tooltip-probe: DRAW n=2 of 2 phase=after-stats") == 1, "probe: a DRAW line per change");
    // 30 occurrences later: one RECT line with the list, the scroll area and the drawn lines
    put(g_tm->frame, 0x40 + 8, uintptr_t{0x9001});
    put(g_tm->frame, 0x1048 + 8, uintptr_t{0x9002});
    for (int i = 0; i < 40; ++i) show();
    CHECK(fake::logged("tooltip-probe: RECT list=1.0,2.0 300.0x1.0 scroll=1.0,2.0 300.0x2.0 line[0]=") == 1,
          "probe: one RECT line per item and phase once the layout settled");
}

void tooltip_no_after_stats_site() {
    prime_tooltip(false);
    probe_start(fake::owner("kiln.ui.values"), "F3");
    arm_tooltip();
    press(6);  // -> after-stats
    show();
    CHECK(g_order == (std::vector<std::string>{"H1:Kiln probe: between the stats and the description (AfterStats)",
                                                "H1:Kiln probe: after the last vanilla line (End)"}),
          "places: without H2 an AfterStats line goes last, in its order");
}

void tooltip_fault_turns_off() {
    prime_tooltip();
    probe_start(fake::owner("kiln.ui.values"), "F3");
    arm_tooltip();
    press(2);  // 16 lines
    g_draw_fault = true;
    show(0xAB);
    CHECK(!tooltip_lines_on() && g_drawn.empty() && fake::rows_off.size() == 1 && fake::rows_off[0] == "ui.tooltip.lines" &&
              fake::logged("native tooltip lines are off for this session: drawing a line into the game's item detail view faulted") == 1,
          "fault: the first faulting draw turns the native lines off for the session and reports the row");
    g_draw_fault = false;
    show(0xAC);
    CHECK(g_drawn.empty(), "fault: nothing is drawn natively afterwards (the details window keeps its lines)");
}

void values_game(uint32_t damage, uint32_t power, std::initializer_list<int32_t> start, std::initializer_list<int32_t> add) {
    g_values_game = true;
    g_values_thread = false;
    g_show_damage = damage;
    g_game_power = power;
    std::memset(g_armor_start, 0, sizeof g_armor_start);
    std::memset(g_game_armor, 0, sizeof g_game_armor);
    std::copy(start.begin(), start.end(), g_armor_start);
    std::copy(add.begin(), add.end(), g_game_armor);
    g_seen.clear();
}
void values_game_off() {
    g_values_game = g_values_thread = false;
    g_show_damage = 0;
    g_piece_adds.clear();
    g_seen.clear();
}
uint32_t record_damage(const uint8_t* rec = nullptr) {
    uint32_t d = 0;
    std::memcpy(&d, (rec ? rec : g_tm->record) + 0x28, 4);
    return d;
}

void tooltip_values_scale() {
    prime_tooltip();
    probe_start(fake::owner("kiln.ui.values"), "F3");
    // the item details window's capture hooks the number draw (the only one that still does): what reaches the game
    CHECK(item_detail_stats_install() && raw_fn("ui.tooltip/StatValueDraw"), "values: the capture's number draw hook");
    arm_tooltip();
    values_game(242, 250, {40}, {3});
    g_stats_draw = true;
    g_stat_in = 21.5f;
    g_stat_values.clear();
    show();
    CHECK(g_seen.size() == 1 && g_seen[0].damage == 242 && g_seen[0].power == 250 && g_seen[0].armor[0] == 43 &&
              g_stat_values == (std::vector<float>{21.5f, 21.5f}),
          "values: scale 1 leaves the record's damage, the power formula, the armour add and the drawn numbers alone");
    press(7);  // -> values-x2
    g_seen.clear();
    g_stat_values.clear();
    show();
    CHECK(g_seen.size() == 1 && g_seen[0].damage == 484 && g_seen[0].power == 500 && g_seen[0].armor[0] == 46 &&
              record_damage() == 242 && fake::logged("tooltip-probe: VALUE 242 -> 484") == 1 &&
              fake::logged("tooltip-probe: VALUE 250 -> 500") == 1,
          "values-x2: the record's damage and the power formula are doubled and the armour add's part (3 -> 6); "
          "the record has its damage back when ItemDetail returns");
    CHECK(g_stat_values == (std::vector<float>{21.5f, 21.5f}),
          "values-x2: the number the game draws is not multiplied again (it comes from the doubled sources: one number, "
          "no 'base > scaled' arrow)");
    g_stats_draw = false;
    values_game_off();
}

// ---- the API: providers registered for the game's tooltip, and value providers ----
struct StyledScript {
    std::vector<std::pair<std::string, uint32_t>> lines;
    std::vector<KilnResult> appends;
};
KilnResult KILN_CALL styled_provider(const KilnUiProviderContext* c, const KilnUiItemView*, KilnUiLineWriter* w, void* user) {
    auto* s = static_cast<StyledScript*>(user);
    s->appends.clear();
    for (const auto& [text, flags] : s->lines) {
        KilnUiTextId id = 0;
        c->text->intern(c, KilnStr{text.data(), text.size()}, &id);
        s->appends.push_back(w->append_line(w, id, flags));
    }
    return KILN_OK;
}
KilnHandle add_styled(KilnOwner o, StyledScript* s, uint32_t flags = KUI_LINES_IN_GAME_TOOLTIP) {
    auto r = reg_record();
    return T()->tooltip_lines_native(o, 0, flags, &styled_provider, s, &r) == KILN_OK && r.ok ? r.handle : 0;
}
void prime_api(bool lines_row = true, bool values_row = true) {
    prime_tooltip();
    if (lines_row) fake::rows.insert("ui.tooltip.lines");
    if (values_row) fake::rows.insert("ui.tooltip.values");
    set_installer(kListValues, &kiln::uivalues::tt::install_values_list);
}

void tooltip_api_lines() {
    static_assert(offsetof(KilnUiValuesApi, tooltip_values) == 136 && offsetof(KilnUiValuesApi, tooltip_native_state) == 144 &&
                  offsetof(KilnUiValuesApi, gemforge_linked_stock) == 152 && sizeof(KilnUiValuesApi) >= 160);  // tooltip_values_flags follows (kiln#249)
    static_assert(offsetof(KilnUiLineWriter, append) == 280 && offsetof(KilnUiLineWriter, append_line) == 288 &&
                  sizeof(KilnUiLineWriter) == 296 && sizeof(KilnUiTooltipNativeState) == 152);
    prime_api();
    CHECK(T()->header.size == sizeof(KilnUiValuesApi) && T()->tooltip_lines_native && T()->tooltip_values &&
              T()->tooltip_native_state,
          "table: the three tooltip slots are appended and covered by header.size");
    const KilnOwner o = fake::owner("mod:tooltip-api");
    StyledScript s;
    s.lines = {{"+12 % fire", KUI_COLOR_POSITIVE}, {"Set: 2 of 4", uint32_t{KUI_COLOR_EPIC} | uint32_t{KUI_LINE_SMALL}},
               {"Affix: sharp", KUI_LINE_AFTER_STATS}};
    LinesScript plain;
    plain.lines = {"only in the window"};
    CHECK(add_styled(o, &s) != 0 && add_lines(o, 0, &plain) != 0 && tooltip_lines_on() && arm_tooltip(),
          "api: a provider for the game's tooltip installs the native sites (row available)");
    show();
    CHECK(g_order == (std::vector<std::string>{"H2:Affix: sharp", "H1:+12 % fire", "H1:Set: 2 of 4"}),
          "api: the provider's lines go into the game's view at their places; a tooltip_lines provider's never");
    CHECK(g_drawn.size() == 3 && g_drawn[1].d.colored && g_drawn[1].d.color_value == kPal[2] && g_drawn[2].d.small &&
              g_drawn[2].d.color_value == kPal[4],
          "api: the colours and the small size the flags name");
    const auto d = read_details(o, 1);
    CHECK(lines_of(d) == (std::vector<std::string>{"+12 % fire", "Set: 2 of 4", "Affix: sharp", "only in the window"}),
          "api: every line is in the details window's snapshot too");
    KilnUiTooltipNativeState ns{};
    ns.size = sizeof ns;
    CHECK(T()->tooltip_native_state(&ns) == KILN_OK && ns.lines_on == 1 && ns.after_stats == 1 && ns.drawn_lines == 3 &&
              ns.probe == 0,
          "state: lines on, AfterStats place, lines drawn counted");
    // invalid flags: a fault of that provider, nothing of its lines anywhere
    StyledScript bad;
    bad.lines = {{"x", 0x200}};
    StyledScript bad_color;
    bad_color.lines = {{"y", 10}};
    add_styled(o, &bad);
    add_styled(o, &bad_color);
    g_drawn.clear();
    show(0xAB);
    CHECK(bad.appends == (std::vector<KilnResult>{KILN_ERR_INVALID_ARGUMENT}) &&
              bad_color.appends == (std::vector<KilnResult>{KILN_ERR_INVALID_ARGUMENT}) && g_drawn.size() == 3 &&
              fake::logged("wrote an invalid line") == 2,
          "api: an unknown flag or colour is an invalid line (a fault), the other providers' lines stay");
    auto r = reg_record();
    CHECK(T()->tooltip_lines_native(o, 0, 4, &lines_provider, &plain, &r) == KILN_ERR_INVALID_ARGUMENT,
          "api: an unknown registration flag is an argument error");
}

KilnResult KILN_CALL unit_scale(const KilnUiProviderContext*, const KilnUiItemView*, float*, void*) { return KILN_OK; }

void tooltip_api_fallback() {
    prime_api(false, false);
    const KilnOwner o = fake::owner("mod:tooltip-fallback");
    StyledScript s;
    s.lines = {{"in the window", KUI_COLOR_RARE}};
    CHECK(add_styled(o, &s) != 0 && !tooltip_lines_on() && arm_lines() && !mid_at("ui.tooltip/DetailContentEnd") &&
              fake::logged("no native tooltip lines: the capability is off or held") == 1,
          "fallback: without ui.tooltip.lines the registration still works and no native site is hooked");
    fill_view_bytes(g_mem.record, 0x5000, 2, 0xAA, 1, 900, 0, 0);
    g_detail_hook(g_mem.record, 0);
    CHECK(lines_of(read_details(o, 1)) == (std::vector<std::string>{"in the window"}) && g_drawn.empty(),
          "fallback: the lines are in Kiln's details window, nothing is drawn natively");
    KilnUiTooltipNativeState ns{};
    ns.size = sizeof ns;
    T()->tooltip_native_state(&ns);
    CHECK(ns.lines_on == 0 && std::string(ns.why) == "the capability is off or held", "state: off, with the reason");
    auto r = reg_record();
    CHECK(T()->tooltip_values(o, 0, &unit_scale, nullptr, &r) == KILN_ERR_UNAVAILABLE,
          "values: without ui.tooltip.values a value provider is refused (UNAVAILABLE)");
}

struct ScaleScript {
    float set = 1;
    KilnResult rc = KILN_OK;
    float seen = 0;
    int calls = 0;
    uint32_t item = 0;
};
KilnResult KILN_CALL scale_provider(const KilnUiProviderContext*, const KilnUiItemView* v, float* scale, void* user) {
    auto* s = static_cast<ScaleScript*>(user);
    ++s->calls;
    s->seen = *scale;
    s->item = v->item;
    *scale = s->set;
    return s->rc;
}
KilnHandle add_scale(KilnOwner o, uint32_t item, ScaleScript* s) {
    auto r = reg_record();
    return T()->tooltip_values(o, item, &scale_provider, s, &r) == KILN_OK && r.ok ? r.handle : 0;
}

void tooltip_api_values() {
    prime_api();
    const KilnOwner o = fake::owner("mod:tooltip-values");
    ScaleScript a, b, refuse, wild, other;
    a.set = 1.5f;
    b.set = 3.0f;  // sees 1.5, sets 3: the product so far is the input
    refuse.set = 99;
    refuse.rc = KILN_ERR_UNAVAILABLE;
    wild.set = 5000;
    other.set = 10;
    add_scale(o, 0, &a);
    add_scale(o, 0, &refuse);
    add_scale(o, 0, &wild);
    add_scale(o, 0, &b);
    add_scale(o, 0xBB, &other);
    CHECK(tooltip_values_on() && arm_tooltip() && raw_fn("ui.tooltip/DetailPower") && raw_fn("ui.tooltip/DetailArmorAdd") &&
              mids_labelled("ui.tooltip/DetailStatsBlockCall") == 0 && !raw_fn("ui.tooltip/StatValueDraw"),
          "values: the first provider installs the value sites (the power formula and the armour add, not the number draw)");
    values_game(100, 101, {50, 50, 50}, {10, 0, 5});
    show();
    CHECK(g_seen.size() == 1 && g_seen[0].damage == 300 && g_seen[0].power == 303 && g_seen[0].armor[0] == 80 &&
              g_seen[0].armor[1] == 50 && g_seen[0].armor[2] == 65 && b.seen == 1.5f && a.item == 0xAA && other.calls == 0,
          "values: providers chain in order (each sees the scale so far: 1.5 then 3), a refusal keeps it, another item's "
          "is skipped; the product scales the damage, the power formula and each armour value's added part");
    CHECK(fake::logged("returned a scale outside 0..1000") == 1 && refuse.calls == 1,
          "values: a scale out of range is a fault; the refusal is not");
    show();
    CHECK(a.calls == 2 && g_seen.size() == 2 && g_seen[1].damage == 300, "values: once per detail occurrence");
    KilnUiTooltipNativeState ns{};
    ns.size = sizeof ns;
    CHECK(T()->tooltip_native_state(&ns) == KILN_OK && ns.values_on == 1 && ns.scaled_values == 6,
          "state: values on; each scaled number counted (damage, power, armour add, twice)");
    values_game_off();
}

// What the factor reaches, and what it does not (b-power-tooltip): the record's damage, the power formula and the armour
// add inside the occurrence of an item whose factor is not 1, in the full view and in the chest's compact hover popup;
// not outside ItemDetail, not on another thread, not in another item's occurrence (nested or not), not the drawn number.
void tooltip_values_reach() {
    prime_api();
    const KilnOwner o = fake::owner("mod:tooltip-reach");
    ScaleScript kept, unit;
    kept.set = 2.5f;
    unit.set = 1.0f;
    add_scale(o, 0xAA, &kept);
    add_scale(o, 0xBB, &unit);
    CHECK(tooltip_values_on() && !raw_fn("ui.tooltip/StatValueDraw") && item_detail_stats_install() &&
              raw_fn("ui.tooltip/StatValueDraw") && arm_tooltip(),
          "reach: values on without a hook on the number draw; the details window's capture adds that hook");
    // Pawz's sword (kiln b-power-tooltip): CUTTING 121 + ICE 121 + three 10 % ice perks = 314.6 from the power 242
    values_game(242, 242, {0, 0, 0, 0, 0, 0, 0, 0, 0}, {7, 0, 0, 0, 0, 0, 0, 0, 1});
    g_values_thread = true;
    g_stats_draw = true;
    g_stat_in = 314.6f;
    g_stat_values.clear();
    show(0xAA);
    CHECK(g_seen.size() == 1 && g_seen[0].damage == 605 && g_seen[0].power == 605,
          "reach: the record's damage (the breakdown's and the perk rows' base) and the power formula (the perk shares' base, "
          "the upgrade preview, the level rows) are 242 x 2.5 = 605");
    CHECK(g_seen.size() == 1 && g_seen[0].armor[0] == 18 && g_seen[0].armor[8] == 3 && g_seen[0].armor[1] == 0,
          "reach: the armour add's part is scaled per value with the server's rounding (7 -> 17.5 -> 18, 1 -> 2.5 -> 3)");
    CHECK(g_seen.size() == 1 && g_seen[0].thread_power == 242,
          "reach: the power formula on another thread (the game's own damage, a job worker) is not scaled");
    CHECK(g_stat_values == (std::vector<float>{314.6f, 314.6f}),
          "reach: the drawn number (inside and after the stats block) is passed as the game computed it (no second "
          "multiplication, so the game's value equals its compare: one number, no arrow)");
    CHECK(record_damage() == 242, "reach: the record's damage is back to 242 after ItemDetail returns");
    g_values_thread = false;
    g_stats_draw = false;
    CHECK(call_power() == 242 && [] {
        int32_t v[9] = {};
        call_armor(v);
        return v[0] == 7;
    }(), "reach: outside ItemDetail the power formula and the armour add are the game's");
    // the chest's hover popup: compact view, the stats block outside the full view's stats window
    put(g_tm->record, 0xbc, uint32_t{2});
    g_seen.clear();
    show(0xAA);
    CHECK(g_seen.size() == 1 && g_seen[0].damage == 605 && g_seen[0].power == 605 && g_seen[0].armor[0] == 18 &&
              record_damage() == 242,
          "reach: the compact hover popup (the chest's item view) gets the same numbers");
    put(g_tm->record, 0xbc, uint32_t{0});
    // factor 1 and an item without a provider: nothing written, nothing changed
    const size_t writes = fake::writes;
    g_seen.clear();
    show(0xBB);
    show(0xCC);
    CHECK(g_seen.size() == 2 && g_seen[0].damage == 242 && g_seen[0].power == 242 && g_seen[0].armor[0] == 7 &&
              g_seen[1].damage == 242 && g_seen[1].power == 242 && fake::writes == writes,
          "reach: factor 1 and another item keep the game's numbers and write nothing");
    // nested: another item's detail inside the kept item's (and the other way): each has its own factor
    alignas(16) uint8_t inner[0x200]{};
    put(inner, 0x170, addr(&g_tm->mode));
    fill_view_bytes(inner, 0x5000, 2, 0xCC, 1, 901, 0, 0);
    put(inner, 0x28, uint32_t{120});
    g_seen.clear();
    g_nested_tooltip_record = inner;
    show(0xAA);
    CHECK(g_seen.size() == 2 && g_seen[0].damage == 120 && g_seen[0].power == 242 && g_seen[1].damage == 605 &&
              g_seen[1].power == 605 && record_damage(inner) == 120 && record_damage() == 242,
          "reach: an unscaled item's detail nested inside the kept item's stays unscaled, the outer one scaled after it");
    fill_view_bytes(inner, 0x5000, 2, 0xAA, 1, 902, 0, 0);
    put(inner, 0x28, uint32_t{120});
    g_seen.clear();
    g_nested_tooltip_record = inner;
    show(0xCC);
    CHECK(g_seen.size() == 2 && g_seen[0].damage == 300 && g_seen[0].power == 605 && g_seen[1].damage == 242 &&
              g_seen[1].power == 242 && record_damage(inner) == 120,
          "reach: the kept item's detail nested inside another's is scaled, the outer one not");
    // an armour piece: the base and its perks into one array round once, as kiln.items rounds the piece on the server
    // (50 + 7 + 7 = 64 x 2.5 = 160; per add it would be 125 + 18 + 18 = 161); a perk row's own number, and the same array
    // zeroed for the next row, start afresh (7 x 2.5 = 17.5 -> 18)
    g_piece_adds = {50, 7, 7};
    g_seen.clear();
    show(0xAA);
    int32_t server[9] = {64}, zero[9] = {};
    kitems::scale::apply_armor(server, zero, 9, 2.5f);
    CHECK(g_seen.size() == 1 && g_seen[0].piece == 160 && server[0] == 160 && g_seen[0].row == 18 && g_seen[0].reused == 18,
          "reach: a piece's base and perks round once as the server's (64 -> 160, not 161); a perk row and a zeroed array "
          "start afresh (7 -> 18)");
    g_seen.clear();
    show(0xBB);
    CHECK(g_seen.size() == 1 && g_seen[0].piece == 64 && g_seen[0].row == 7 && g_seen[0].reused == 7,
          "reach: factor 1 leaves the piece and its rows alone");
    g_piece_adds.clear();
    // ItemDetail returns to the address its entry wrote, whatever the offset reads by then (another thread's install)
    g_values_drop_offset = true;
    g_seen.clear();
    show(0xAA);
    g_values_drop_offset = false;
    CHECK(g_seen.size() == 1 && g_seen[0].damage == 605 && record_damage() == 242,
          "reach: the record's damage goes back where the entry wrote it, even if the offset was cleared meanwhile");
    tt::g_view_damage.store(0x28, std::memory_order_relaxed);
    // a record whose write faults: the game's numbers, nothing scaled from it
    const auto write_was = env().write;
    env().write = +[](uintptr_t, const void*, size_t) { return false; };
    g_seen.clear();
    show(0xAA);
    CHECK(g_seen.size() == 1 && g_seen[0].damage == 242 && g_seen[0].power == 242 && g_seen[0].armor[0] == 7 &&
              record_damage() == 242 && fake::logged("writing an item detail's damage failed") == 1,
          "reach: a record that cannot be written keeps the game's numbers in the whole view (never half scaled)");
    env().write = write_was;
    values_game_off();
}

// A build whose ArmorSetup is not the nine values Kiln scales (sigdb ui/armor.isSet): the values refuse, none of their
// hooks go in, the row goes off with the reason, and the game's numbers show.
void tooltip_values_armor_layout() {
    prime_api();
    fake::constants["ui/armor.isSet"] = 0x28;  // ten shares
    ScaleScript s;
    s.set = 2.0f;
    add_scale(fake::owner("mod:tooltip-layout"), 0, &s);
    KilnUiTooltipNativeState ns{};
    ns.size = sizeof ns;
    CHECK(!tooltip_values_on() && !raw_fn("ui.tooltip/DetailPower") && !raw_fn("ui.tooltip/DetailArmorAdd") &&
              fake::logged("item armour is not the nine values Kiln scales") == 1 &&
              T()->tooltip_native_state(&ns) == KILN_OK && ns.values_on == 0,
          "layout: armour shares other than nine refuse the values (no power or armour hook, the game's numbers)");
    fake::constants["ui/armor.isSet"] = 0x24;
}

// The rounding is kiln.items' (native/services/items/scale_logic.h): the server's power and armour for the same factor.
void tooltip_values_rounding() {
    bool power_same = true, armor_same = true;
    for (float sc : {0.0f, 0.1f, 0.5f, 0.75f, 1.0f, 1.5f, 2.5f, 3.0f, 7.284f, 100.0f, 1000.0f})
        for (uint32_t v : {0u, 1u, 2u, 3u, 7u, 121u, 242u, 314u, 999u, 65535u, 1000000u, 1073741824u}) {
            power_same = power_same && tt::scale_power(v, sc) == static_cast<uint32_t>(kitems::scale::apply(static_cast<int32_t>(v), sc));
            int32_t a[9], b[9], before[9];
            int64_t added[9];
            for (int i = 0; i < 9; ++i) {
                before[i] = static_cast<int32_t>(i * 13) - 40;
                added[i] = static_cast<int64_t>(v % 5000) * (i % 3);
                b[i] = before[i] + static_cast<int32_t>(added[i]);
            }
            tt::scale_run(a, before, added, sc);
            kitems::scale::apply_armor(b, before, 9, sc);
            armor_same = armor_same && std::memcmp(a, b, sizeof a) == 0;
        }
    CHECK(power_same && armor_same, "rounding: power and armour scale exactly as kiln.items does on the server");
}

void tooltip_constructor_extents() {
    for (int bad = 0; bad < 6; ++bad) {
        prime_tooltip();
        fake::constants["ui/text.lastDword"] = 0x140;
        fake::constants["ui/frame.lastByte"] = 0x22;
        if (bad == 0) fake::constants.erase("ui/text.lastDword");
        if (bad == 1) fake::constants.erase("ui/frame.lastByte");
        if (bad == 2) fake::constants["ui/text.lastDword"] = 0x200;
        if (bad == 3) fake::constants["ui/frame.lastByte"] = 0x80;
        if (bad == 4) fake::constants["ui/text.lastDword"] = -1;
        if (bad == 5) fake::constants["ui/frame.lastByte"] = -1;
        std::string why;
        CHECK(!tt::load_lines_layout(&why) && why.find("extent") != std::string::npos,
              "tooltip: an absent/odd constructor extent refuses the native text recipe (%d)", bad);
    }
}

void tooltip_compact_hover() {
    prime_api();
    const KilnOwner o = fake::owner("mod:tooltip-compact");
    StyledScript s;
    s.lines = {{"After stats line", uint32_t{KUI_COLOR_POSITIVE} | uint32_t{KUI_LINE_AFTER_STATS}},
               {"End line", KUI_COLOR_LEGENDARY}};
    CHECK(add_styled(o, &s) != 0 && tooltip_lines_on() && arm_tooltip() &&
              mids_labelled("ui.tooltip/DetailLinesAppend") == 1,
          "compact: provider for native tooltip hooks DetailLinesAppend too");
    // Hover popup (Character/Chest itemViewerWindow): compact = 2, mode = 0. H2/H1 are skipped; only DetailLinesAppend
    // runs (with r15 zeroed). Both lines must draw natively with left alignment (0x101) since the view has an item.
    put(g_tm->record, 0xbc, uint32_t{2});
    g_tm->mode = 0;
    put(g_tm->record, 0x170, addr(&g_tm->mode));
    show(0xFC548DEFu);
    CHECK(g_order == (std::vector<std::string>{"Append:After stats line", "Append:End line"}) && g_drawn.size() == 2 &&
              g_drawn[0].d.align == 0x101 && g_drawn[1].d.align == 0x101 && g_drawn[0].d.color_value == kPal[2] &&
              g_drawn[1].d.color_value == kPal[5],
          "compact: hover popup draws lines at DetailLinesAppend with item alignment 0x101 despite zeroed r15");
    // NULL mode pointer is also mode 0 in ItemDetail (0xc1cd2f: je -> r13d = 0)
    g_drawn.clear();
    g_order.clear();
    put(g_tm->record, 0x170, uintptr_t{0});
    show(0xFC548DEFu);
    CHECK(g_drawn.size() == 2 && g_order.size() == 2, "compact: null mode pointer counts as mode 0");
    // Non-zero mode (upgrade/salvage/socket sub-screen): DetailLinesAppend does not draw tooltip lines
    g_drawn.clear();
    g_order.clear();
    g_tm->mode = 1;
    put(g_tm->record, 0x170, addr(&g_tm->mode));
    show(0xFC548DEFu);
    CHECK(g_drawn.empty(), "compact: mode != 0 draws nothing at DetailLinesAppend");
    // Suppressed mode (compact == 4) and full scroll view (compact == 0): DetailLinesAppend never draws
    g_drawn.clear();
    g_order.clear();
    g_tm->mode = 0;
    put(g_tm->record, 0xbc, uint32_t{4});
    show(0xFC548DEFu);
    CHECK(g_drawn.empty(), "compact: compact == 4 draws nothing");
    put(g_tm->record, 0xbc, uint32_t{0});
    show(0xFC548DEFu);
    CHECK(g_order == (std::vector<std::string>{"H2:After stats line", "H1:End line"}) && g_drawn.size() == 2,
          "compact: full view (compact == 0) draws only at H2/H1, never again at DetailLinesAppend");
    // Probe in compact mode: must not dereference uninitialized content/scroll scopes on the frame
    prime_tooltip();
    probe_start(fake::owner("kiln.ui.values"), "F3");
    arm_tooltip();
    put(g_tm->record, 0xbc, uint32_t{2});
    put(g_tm->frame, 0x40 + 8, uintptr_t{0xDEAD0001u});
    put(g_tm->frame, 0x1048 + 8, uintptr_t{0xDEAD0002u});
    press();  // -> short
    for (int i = 0; i < 40; ++i) show();
    CHECK(g_drawn.size() == 40 && fake::logged("tooltip-probe: SITE append") == 1 &&
              fake::logged("tooltip-probe: RECT list=none scroll=none line[0]=") == 1,
          "compact probe: logs SITE append and skips uninitialized content/scroll scopes in RECT");
}

void tooltip_compact_hover_edges() {
    // Red-first: End provider registered before AfterStats provider must still render AfterStats before End in compact mode
    prime_api();
    const KilnOwner o_end = fake::owner("mod:compact-end-first");
    const KilnOwner o_after = fake::owner("mod:compact-after-second");
    StyledScript s_end;
    s_end.lines = {{"End first", KUI_COLOR_LEGENDARY}};
    StyledScript s_after;
    s_after.lines = {{"AfterStats second", uint32_t{KUI_COLOR_POSITIVE} | uint32_t{KUI_LINE_AFTER_STATS}}};
    CHECK(add_styled(o_end, &s_end) != 0 && add_styled(o_after, &s_after) != 0 && arm_tooltip(),
          "compact edges: registered End provider before AfterStats provider");
    g_tm->mode = 0;
    put(g_tm->record, 0x170, addr(&g_tm->mode));
    for (uint32_t cval : {uint32_t{2}, uint32_t{1}}) {
        g_drawn.clear();
        g_order.clear();
        put(g_tm->record, 0xbc, cval);
        show(0x1234u);
        CHECK(g_order == (std::vector<std::string>{"Append:AfterStats second", "Append:End first"}),
              "compact=%u: AfterStats provider precedes End provider regardless of registration order", cval);
    }
    g_drawn.clear();
    g_order.clear();
    put(g_tm->record, 0xbc, uint32_t{0});
    show(0x1234u);
    CHECK(g_order == (std::vector<std::string>{"H2:AfterStats second", "H1:End first"}),
          "compact=0: AfterStats provider still hits H2 before End provider at H1");

    // Empty string, UTF-8, Small + Color, and 16-line limit in compact mode
    prime_api();
    const KilnOwner o_many = fake::owner("mod:compact-many");
    StyledScript s_many;
    s_many.lines.push_back({"", KUI_COLOR_DEFAULT});
    s_many.lines.push_back({"Fire +12 \xc3\xa9", uint32_t{KUI_COLOR_EPIC} | uint32_t{KUI_LINE_SMALL}});
    for (int i = 2; i < 15; ++i) s_many.lines.push_back({"L" + std::to_string(i), KUI_COLOR_DEFAULT});
    s_many.lines.push_back({"Top priority", KUI_LINE_AFTER_STATS});
    CHECK(add_styled(o_many, &s_many) != 0 && arm_tooltip(), "compact many: 16 lines registered");
    g_tm->mode = 0;
    put(g_tm->record, 0x170, addr(&g_tm->mode));
    put(g_tm->record, 0xbc, uint32_t{2});
    show(0x5678u);
    CHECK(g_drawn.size() == 16 && g_drawn[0].text == "Top priority" && g_drawn[1].text.empty() &&
              g_drawn[2].text == "Fire +12 \xc3\xa9" && g_drawn[2].d.small && g_drawn[2].d.small_size == 0.75f &&
              g_drawn[2].d.color_value == kPal[4],
          "compact many: draws all 16 lines (AfterStats first, empty string, UTF-8, Small+Epic)");

    // Sequential & nested ItemDetail calls in one frame: no leakage of content_end_seen/drawn/align
    prime_api();
    const KilnOwner o_seq = fake::owner("mod:compact-seq");
    StyledScript s_seq;
    s_seq.lines = {{"A", KUI_LINE_AFTER_STATS}, {"E", KUI_COLOR_COMMON}};
    CHECK(add_styled(o_seq, &s_seq) != 0 && arm_tooltip(), "compact seq: setup");
    g_tm->mode = 0;
    put(g_tm->record, 0x170, addr(&g_tm->mode));
    // Sequential compact=0 -> compact=2 -> compact=2 (item=0 skips providers) -> compact=0
    put(g_tm->record, 0xbc, uint32_t{0});
    show(0xAAu);
    put(g_tm->record, 0xbc, uint32_t{2});
    show(0xBBu);
    put(g_tm->record, 0xbc, uint32_t{2});
    show(0u);
    put(g_tm->record, 0xbc, uint32_t{0});
    show(0xCCu);
    CHECK(g_order == (std::vector<std::string>{"H2:A", "H1:E", "Append:A", "Append:E", "H2:A", "H1:E"}) &&
              g_drawn.size() == 6 && g_drawn[2].d.align == 0x101 && g_drawn[4].d.align == 0x101,
          "sequential: no content_end_seen or align leakage across compact=0/2 and empty item");

    // Nested ItemDetail: outer compact=2 nests inner compact=0, and outer compact=0 nests inner compact=2
    alignas(16) uint8_t inner_rec[0x200]{};
    std::memset(inner_rec, 0, sizeof inner_rec);
    put(inner_rec, 0x170, addr(&g_tm->mode));
    fill_view_bytes(inner_rec, 0x5000, 2, 0xCCu, 1, 900, 0, 0);
    put(inner_rec, 0x2d, uint8_t{3});
    put(inner_rec, 0x2e, uint8_t{1});
    g_drawn.clear();
    g_order.clear();
    put(g_tm->record, 0xbc, uint32_t{2});
    put(inner_rec, 0xbc, uint32_t{0});
    g_nested_tooltip_record = inner_rec;
    show(0xDDu);
    CHECK(g_order == (std::vector<std::string>{"H2:A", "H1:E", "Append:A", "Append:E"}) && g_drawn.size() == 4,
          "nested: outer compact=2 nesting inner compact=0 isolates content_end_seen cleanly");

    g_drawn.clear();
    g_order.clear();
    put(g_tm->record, 0xbc, uint32_t{0});
    put(inner_rec, 0xbc, uint32_t{2});
    g_nested_tooltip_record = inner_rec;
    show(0xEEu);
    CHECK(g_order == (std::vector<std::string>{"Append:A", "Append:E", "H2:A", "H1:E"}) && g_drawn.size() == 4,
          "nested: outer compact=0 nesting inner compact=2 isolates DetailCopy and draw state cleanly");

    // Reverse hook install order: probe_start installs ui.tooltip/DetailLinesAppend BEFORE add_styled installs ui.values
    prime_api();
    CHECK(probe_start(fake::owner("kiln.ui.values"), "F3"), "reverse install: probe_start installs ui.tooltip first");
    const KilnOwner o_rev = fake::owner("mod:compact-rev");
    StyledScript s_rev;
    s_rev.lines = {{"Rev end", KUI_COLOR_RARE}, {"Rev after", KUI_LINE_AFTER_STATS}};
    CHECK(add_styled(o_rev, &s_rev) != 0 && arm_tooltip(), "reverse install: add_styled installs ui.values after ui.tooltip");
    g_tm->mode = 0;
    put(g_tm->record, 0x170, addr(&g_tm->mode));
    put(g_tm->record, 0xbc, uint32_t{2});
    show(0xFE01u);
    CHECK(g_order == (std::vector<std::string>{"Append:Rev after", "Append:Rev end"}) && g_drawn.size() == 2 &&
              lines_of(read_details(o_rev, 1)) == (std::vector<std::string>{"Rev end", "Rev after"}),
          "reverse install: compact draws once in AfterStats-before-End order and collects snapshot");
    g_drawn.clear();
    g_order.clear();
    g_tm->mode = 1;
    put(g_tm->record, 0xbc, uint32_t{0});
    show(0xFE02u);
    CHECK(g_drawn.empty() && lines_of(read_details(o_rev, 1)) == (std::vector<std::string>{"Rev end", "Rev after"}),
          "reverse install: non-zero mode still collects snapshot when on_lines_append skips native draw");

    // Compact alignment when probe draws with item==0 vs item!=0 (both with r15==0 at DetailLinesAppend)
    prime_api();
    probe_start(fake::owner("kiln.ui.values"), "F3");
    arm_tooltip();
    put(g_tm->record, 0xbc, uint32_t{2});
    press();  // -> short
    show(0u);
    show(0xBBu);
    CHECK(g_drawn.size() == 2 && g_drawn[0].d.align == 0x102 && g_drawn[1].d.align == 0x101,
          "compact alignment: item==0 -> 0x102, item!=0 -> 0x101 despite zeroed r15");
}

void tooltip_tests() {
    tooltip_constructor_extents();
    tooltip_api_lines();
    tooltip_api_fallback();
    tooltip_api_values();
    tooltip_values_reach();
    tooltip_values_armor_layout();
    tooltip_values_rounding();
    tooltip_compact_hover();
    tooltip_compact_hover_edges();
    tooltip_probe_installs();
    tooltip_probe_lines();
    tooltip_no_after_stats_site();
    tooltip_fault_turns_off();
    tooltip_values_scale();
}
