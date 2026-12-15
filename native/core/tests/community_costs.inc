// SPDX-License-Identifier: MIT
// Single-threaded host fixture costs. The separate --actions study pairs
// calls with their nearest v1 controls. Stage/close only measure view ownership.
uint32_t sum_action(void*, Site::Input input) {
    measure_original(nullptr, input.item);
    return input.item + input.amount;
}

#if defined(KILN_BENCH_CALLERS)
void caller_width(bool first) {
    constexpr unsigned n = 64000;
    Site::Lease lease{nullptr, [](void*) noexcept { return true; }, [](void*) noexcept {}, nullptr};
    for (auto count : {1u, 8u, 64u, 256u}) {
        Site site(nullptr, sum_action, nullptr, KILN_GF_MODE_CALL);
        KilnHandle key = 0;
        const auto chosen = first ? 1u : count;
        for (unsigned owner = 1; owner <= count; ++owner) {
            auto ticket = site.stage_call(owner, lease);
            require_measure(ticket != 0, "stage bound callers");
            if (owner == chosen) key = ticket;
        }
        require_measure(site.publish() && site.ready(chosen, key), "stage complete");
        auto work = [&](unsigned i) {
            auto value = site.call(chosen, key, {i, 7});
            require_measure(value.status == Site::Status::Ok && value.value == i + 7, "exact caller result");
            return value.value;
        };
        time_calls(1024, work);
        auto cost = time_calls(n, work);
        require_measure(!cost.locks && visits.original == n && visits.notified == 0 &&
                        visits.sum == uint64_t(n) * (n + 1) / 2, "caller reach and mutex count");
        write_cost("caller", "tick", 1, 0, count, 0, n, cost);
    }
}
#endif

void view_costs() {
    constexpr unsigned n = 128;
    std::array<std::unique_ptr<Site>, n> installed;
    std::array<KilnHandle, n> handles{};
    unsigned released = 0;
    Site::Lease lease{&released, [](void*) noexcept { return true; }, [](void*) noexcept {},
                      [](void* ctx) noexcept { ++*static_cast<unsigned*>(ctx); }};
    auto lifecycle = [&](const char* label, auto work) {
        write_cost(label, "tick", 1, 1, 1, 0, n, time_calls(n, [&](unsigned i) {
            work(i - 1);
            return i;
        }));
    };
    lifecycle("fixture-install", [&](unsigned i) {
        installed[i] = std::make_unique<Site>(nullptr, sum_action, nullptr, KILN_GF_MODE_CALL);
    });
    auto stage = [&](unsigned i) {
        handles[i] = installed[i]->stage_call(7, lease);
        require_measure(handles[i] != 0, "stage");
    };
    auto close = [&](unsigned i) { require_measure(installed[i]->close(7, handles[i]), "close"); };
    lifecycle("stage-call", stage);
    lifecycle("unpublished-rollback", close);
    require_measure(released == n, "rollback release");
    for (unsigned i = 0; i < n; ++i) stage(i);
    lifecycle("publish-call", [&](unsigned i) { require_measure(installed[i]->publish() == 2, "publish"); });
    for (unsigned i = 0; i < n; ++i)
        require_measure(installed[i]->ready(7, handles[i]), "exact ticket");
    lifecycle("withdraw-call", close);
    require_measure(released == n, "publication holds old lease");
    lifecycle("idle-drain", [&](unsigned i) { require_measure(installed[i]->publish() == 3, "retire"); });
    require_measure(released == 2 * n, "last reader gone");
    lifecycle("fixture-destroy", [&](unsigned i) { installed[i].reset(); });
}

void action_costs() {
    constexpr unsigned n = 64000;
    Site::Lease lease{nullptr, [](void*) noexcept { return true; }, [](void*) noexcept {}, nullptr};
    auto run = [&](const char* name, Site& site, KilnHandle ticket, unsigned expected, unsigned listeners,
                   bool cancelled = false, bool tap = false, bool forced = false) {
        auto work = [&](unsigned i) {
            auto result = tap ? site.sample({i, 7}, forced) : site.call(7, ticket, {i, 7}, forced);
            require_measure(result.status == (cancelled ? Site::Status::Cancelled : Site::Status::Ok) &&
                            result.value == (tap ? expected : i + expected), "action outcome");
            return result.value;
        };
        time_calls(1024, work);
        auto cost = time_calls(n, work);
        require_measure(cost.locks == (forced ? n : 0), "action mutex count");
        require_measure(visits.original == (tap || cancelled ? 0u : n), "action original");
        require_measure(visits.notified == n * listeners, "action links");
        require_measure(visits.sum == (listeners + (tap || cancelled ? 0ull : 1ull)) * n * (n + 1) / 2,
                        "action payloads");
        write_cost(name, "tick", 1, listeners, listeners ? 2 : 1, 0, n, cost);
    };
    auto before = [](void* ctx, Site::Edit* edit) { return measure_notify(ctx, edit->input.item); };
    auto edit = [](void* ctx, Site::Edit* edit) {
        ++edit->input.amount;
        return measure_notify(ctx, edit->input.item);
    };
    auto cancel = [](void* ctx, Site::Edit* edit) {
        edit->cancel = 1;
        edit->value = edit->input.item + 99;
        return measure_notify(ctx, edit->input.item);
    };
    auto after = [](void* ctx, const Site::Outcome* out) { return measure_notify(ctx, out->input.item); };
    auto replace = [](void* ctx, Site::Input input, KilnHandle original, uint32_t* value) -> int32_t {
        auto result = static_cast<Site*>(ctx)->original(8, original);
        if (result.status != Site::Status::Ok) return 0;
        *value = result.value + 1;
        return measure_notify(ctx, input.item);
    };
    auto tap = [](void* ctx, Site::Input input, uint32_t* amount) {
        if (amount) ++*amount;
        return measure_notify(ctx, input.item);
    };
    Site site(nullptr, sum_action, nullptr, KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER |
        KILN_GF_MODE_OVERRIDE | KILN_GF_MODE_CANCEL | Site::edit_arguments | Site::observe_amount | Site::edit_amount);
    const auto caller = site.stage_call(7, lease);
    require_measure(caller && site.publish(), "stage caller");
    run("bound-call", site, caller, 7, 0);
    run("pinned-call", site, caller, 7, 0, false, false, true);
    auto measure = [&](const char* name, KilnHandle token, unsigned expected, unsigned count = 1,
                       bool cancelled = false, bool is_tap = false) {
        require_measure(token && site.publish() && site.ready(8, token), "handler");
        run(name, site, caller, expected, count, cancelled, is_tap);
        require_measure(site.close(8, token) && site.publish(), "withdraw handler");
    };
    Site::Handler first{lease, nullptr, before, nullptr, KILN_GF_MODE_BEFORE};
    Site::Handler last{lease, nullptr, nullptr, after, KILN_GF_MODE_AFTER};
    measure("call-before", site.stage_handler(8, 0, first), 7);
    measure("call-after", site.stage_handler(8, 0, last), 7);
    measure("call-pair", site.stage_pair(8, 0, first, last), 7, 2);
    measure("call-edit", site.stage_handler(8, 0, {lease, nullptr, edit, nullptr,
        KILN_GF_MODE_BEFORE | Site::edit_arguments}), 8);
    measure("call-cancel", site.stage_handler(8, 0, {lease, nullptr, cancel, nullptr,
        KILN_GF_MODE_BEFORE | KILN_GF_MODE_CANCEL}), 99, 1, true);
    lease.context = &site;
    measure("call-original", site.stage_handler(8, 0,
        {lease, nullptr, nullptr, nullptr, KILN_GF_MODE_OVERRIDE, replace}), 8);
    measure("tap-observe", site.stage_tap(8, 0, lease, tap, false, nullptr), 7, 1, false, true);
    measure("tap-edit", site.stage_tap(8, 0, lease, tap, true, nullptr), 8, 1, false, true);
    view_costs();
}
