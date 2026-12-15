// SPDX-License-Identifier: MIT
// Included inside ui_values_tooltip.cpp's tt namespace. The StatsModel returned in RAX
// belongs to this one ItemDetail call. Never follow an array pointer outside its stack model.
namespace copy_stats {
constexpr const char* kRow = "ui.tooltip.stats";
struct Layout {
    int64_t has_stats, primary_type, primary, primary_value, secondary, has_secondary;
    int64_t stats, stats_count, stats_cap, stats_inline, buffs, buffs_count, buffs_cap, buffs_inline;
    int64_t has_buff, applied_buff, duration;
};
Layout layout{};
constexpr uint32_t kDuration = 0x86a75e07u, kBlock = 0xc5da2855u, kParry = 0xcb17623bu;

// keen::ImpactUiValue (Hotfix 9 reflection and the game's push/evaluate pair, docs/re/items.md §30).
struct Value {
    uint32_t label;
    uint8_t format;
    uint8_t pad[3];
    int32_t raw;
    uint8_t scale[24];
    uint8_t is_signed, scaled, tail[2];
};
static_assert(sizeof(Value) == 40 && offsetof(Value, raw) == 8 && offsetof(Value, scaled) == 37);
constexpr uint64_t kInline = 16;

bool resolve(Layout& l) {
    // These exact offsets are also rechecked for every qualified SHA by item_configs_sigdb_test.py.
    const auto field = [](const char* key, int64_t& val, int64_t expected) {
        return cst(key, &val) && val == expected;
    };
    return field("ui/statsModel.hasStats", l.has_stats, 8) && field("ui/statsModel.primaryType", l.primary_type, 9) &&
           field("ui/statsModel.primaryId", l.primary, 16) && field("ui/statsModel.primaryVal", l.primary_value, 20) &&
           field("ui/statsModel.secondaryId", l.secondary, 24) && field("ui/statsModel.hasSecondary", l.has_secondary, 32) &&
           field("ui/statsModel.statRows", l.stats, 40) && field("ui/statsModel.statCount", l.stats_count, 48) &&
           field("ui/statsModel.statCap", l.stats_cap, 56) && field("ui/statsModel.statInline", l.stats_inline, 80) &&
           field("ui/statsModel.buffRows", l.buffs, 720) && field("ui/statsModel.buffCount", l.buffs_count, 728) &&
           field("ui/statsModel.buffCap", l.buffs_cap, 736) && field("ui/statsModel.buffInline", l.buffs_inline, 760) &&
           field("ui/statsModel.hasBuff", l.has_buff, 1400) && field("ui/statsModel.appliedBuff", l.applied_buff, 2008) &&
           field("ui/statsModel.buffDuration", l.duration, 2016);
}

struct Rows {
    uintptr_t start = 0;
    uint64_t count = 0;
    bool read(uintptr_t model, int64_t array, int64_t length, int64_t capacity, int64_t storage) {
        uint64_t cap = 0;
        return game_read(model + array, &start) && start == model + storage && game_read(model + capacity, &cap) &&
               cap == kInline && game_read(model + length, &count) && count <= cap;
    }

    bool find(const KilnUiStatRow& row, uintptr_t& match) const {
        for (uint64_t i = 0; i < count; ++i) {
            const uintptr_t addr = start + i * sizeof(Value);
            Value value{};
            if (!game_read(addr, &value)) return false;
            if (value.label != row.label) continue;
            // No guessing between two rows, or applying a level scale to an absolute number a second time.
            if (match || value.format != row.format || value.scaled) return false;
            match = addr + offsetof(Value, raw);
        }
        return true;
    }
};

bool replace(uintptr_t model, const KilnUiStatRow& row) {
    const auto& l = layout;
    uint8_t has_stats = 0, has_buff = 0;
    if (!env().write || !game_read(model + l.has_stats, &has_stats) || has_stats > 1 ||
        !game_read(model + l.has_buff, &has_buff) || has_buff > 1) return false;
    if (row.label == kDuration) {
        uintptr_t applied = 0;
        if (!has_stats || !has_buff || row.format != 2 || row.value < 0 ||
            !game_read(model + l.applied_buff, &applied) || !applied) return false;
        const int64_t ns = static_cast<int64_t>(row.value) * 1000000;
        return env().write(model + l.duration, &ns, sizeof ns);
    }
    // These labels can be level-derived totals. The primary/secondary floats are the
    // comparison operands only. Changing one would create a spurious upgrade arrow.
    uint8_t primary_type = 0, has_secondary = 0;
    uint32_t label = 0;
    if (!game_read(model + l.primary_type, &primary_type) || primary_type > 4 ||
        !game_read(model + l.has_secondary, &has_secondary) || has_secondary > 1 ||
        (primary_type && (!game_read(model + l.primary, &label) || label == row.label)) ||
        (has_secondary && (!game_read(model + l.secondary, &label) || label == row.label))) return false;
    // Shield comparison values come from level formulas. Other equipment can have
    // ordinary flat block and parry rows, but only replace a row the game actually built.
    const bool shield_stat = row.label == kBlock || row.label == kParry;
    if (shield_stat && primary_type == 4) return false;
    Rows stats, buffs;
    uintptr_t match = 0;
    if (!stats.read(model, l.stats, l.stats_count, l.stats_cap, l.stats_inline) ||
        !buffs.read(model, l.buffs, l.buffs_count, l.buffs_cap, l.buffs_inline) ||
        !stats.find(row, match) || (has_buff && !buffs.find(row, match))) return false;
    // The buff builder has already evaluated these rows against the world. The
    // ordinary stat list evaluates at draw time and still accepts raw values here.
    if (match >= buffs.start && (row.label == 0x3ec16e84u || row.label == 0xbe5b2600u)) return false;
    if (match) return has_stats && env().write(match, &row.value, sizeof row.value);
    if (shield_stat || (!has_stats && stats.count != 0)) return false;
    if (!(row.flags & 2) || has_buff || stats.count >= kInline || row.value == 0) return false;
    Value value{};
    value.label = row.label;
    value.format = static_cast<uint8_t>(row.format);
    value.raw = row.value;
    value.is_signed = static_cast<uint8_t>(row.flags & 1);
    const uint64_t next = stats.count + 1;
    if (!env().write(stats.start + stats.count * sizeof value, &value, sizeof value) ||
        !env().write(model + l.stats_count, &next, sizeof next)) return false;
    // Both draw paths test this byte before reading the list, including a previously empty model.
    const uint8_t yes = 1;
    if (has_stats || env().write(model + l.has_stats, &yes, sizeof yes)) return true;
    env().write(model + l.stats_count, &stats.count, sizeof stats.count);
    return false;
}

void apply(uintptr_t model, bool has_info) {
    if (!model || !has_info || !any(kListStats) || !env().call_stats) return;
    uintptr_t record = 0;
    auto* c = current_detail();
    if (!c || !c->ok || !game_read(model, &record) || !record || c->record != record) return;
    KilnUiItemView view{};
    ChainStamp stamp;
    if (!occurrence_view(*c, &view, &stamp)) return;
    prove_detail_server_entity(&view);
    if (!(view.flags & KUI_SERVER_ENTITY) || !view.server_entity) return;
    const auto list = providers(kListStats);
    for (const auto& sp : *list) {
        Provider& p = *sp;
        if (!provider_live(p)) continue;
        KilnUiStatRows rows{};
        rows.size = sizeof rows;
        KilnResult rc = KILN_ERR_INTERNAL;
        CallState cs;
        cs.magic = kCallMagic;
        cs.provider = &p;
        bool called;
        {
            CallScope scope(&cs);
            called = env().call_stats(reinterpret_cast<KilnUiStatsFn>(p.fn), &view, &rows, p.user, &rc);
        }
        if (!provider_live(p) || current_detail() != c) continue;
        if (!called || rc == KILN_ERR_INTERNAL || rows.size != sizeof rows || rows.count > KUI_STAT_MAX) {
            fault(p, "invalid item stat provider");
            continue;
        }
        if (rc != KILN_OK) { refused(p, KUI_REJECTED); continue; }
        for (uint32_t i = 0; i < rows.count; ++i) {
            const auto& row = rows.rows[i];
            if (!row.label || row.format > 4 || (row.flags & ~3u)) continue;
            uint32_t slot = 0;
            while (slot < c->shown_count && c->shown_stats[slot].label != row.label) ++slot;
            if (slot == std::size(c->shown_stats) || !replace(model, row)) continue;
            c->shown_stats[slot] = {row.label, row.value};
            if (slot == c->shown_count) ++c->shown_count;
        }
        succeeded(p);
    }
}

void KILN_CALL on_model(KilnRegisters* r, void*) {
    if (r) apply(r->rax, r->r15 != 0);
}

bool install(uint32_t list) {
    std::lock_guard lk(g_mu);
    std::string why;
    uintptr_t site = 0;
    if (list != kListStats || !row_allowed(kRow) || !env().layout_supported || !env().layout_supported() ||
        !env().qualified || !env().qualified(kRow, &why) || !sig_symbol("ui/DetailStatsModel", &site) ||
        !load_view_layout(&g_l.view) || !resolve(layout) || !detail_hook_install()) return false;
    if (const KilnGateFunctionsApi* api = gf_api()) {
        auto sub = gf::ui::itemDetail::tap_statsModel::observe(
            api, 0, [](const gf::ui::itemDetail::tap_statsModel::Event& ev) {
                apply(reinterpret_cast<uintptr_t>(ev.statsModel), ev.itemInfo != nullptr);
            }, 0, KILN_GF_SUB_CHECKED, "ui.tooltip/CopyStats");
        if (!sub) return false;
        tt_gf_subs().copy_stats = std::move(sub);
        return true;
    }
    return env().hook_mid && env().hook_mid(site, "ui.tooltip/CopyStats", &on_model) == KILN_OK;
}
struct Installer {
    Installer() { set_installer(kListStats, &install); }
} installer;
}  // namespace copy_stats
