// SPDX-License-Identifier: MIT
// Closest v1 controls for the additional tick-only modes. No extra view,
// generation or pair machinery is added to v1. See bench/README.md.
void existing_action_costs() {
    constexpr unsigned n = 64000;
    constexpr uint32_t checked = KILN_GF_SUB_ADVANCED_MOD | KILN_GF_SUB_CHECKED;
    constexpr TapDesc amount{"amount", "bench/amount", "", KILN_GF_TAP_MODIFY, true,
        KILN_GF_REG_RCX | KILN_GF_REG_RDX, KILN_GF_REG_RDX};
    const FuncDesc descriptor{"bench.action", "Action", "bench/action", "", 1,
        KILN_GF_SIDE_SERVER, KILN_GF_THREAD_SERVER_TICK, KILN_GF_STABILITY_ADVANCED,
        KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_OVERRIDE | KILN_GF_MODE_CANCEL,
        2, 0, KILN_SIG_U32, 4, false, &amount, 1};
    auto env = make_env(&g_plain_slot);
    static const auto action_tick = std::this_thread::get_id();
    env.owner_access = [](void*, KilnOwner owner) { return OwnerAccess{owner == 7 || owner == 8, true}; };
    env.on_thread = [](void*, uint32_t kind) {
        return kind == KILN_GF_THREAD_SERVER_TICK && std::this_thread::get_id() == action_tick;
    };
    env.call_with_frame = [](void* ctx, uintptr_t, KilnCallFrame* frame, uint32_t) {
        measure_original(ctx, static_cast<uint32_t>(frame->gpr[0]));
        frame->rax = frame->gpr[0] + frame->gpr[1];
        return true;
    };
    env.guarded_invoke_sub = [](void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user, volatile const bool*) {
        try { fn(call, user); return true; }
        catch (...) { return false; }
    };
    env.guarded_invoke_tap = [](void*, KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller, void* user) {
        try { fn(regs, caller, user); return true; }
        catch (...) { return false; }
    };
    GameFunctionsCore core(env, &descriptor, 1);
    auto run = [&](const char* name, unsigned expected, unsigned listeners, bool cancelled = false, bool tap = false) {
        auto work = [&](unsigned i) -> uint32_t {
            if (tap) {
                KilnRegisters regs{};
                regs.rcx = i;
                regs.rdx = 7;
                core.dispatch_tap(0, 0, &regs, 0);
                require_measure(regs.rcx == i && regs.rdx == expected, "v1 tap outcome");
                return static_cast<uint32_t>(regs.rdx);
            }
            KilnCallFrame frame{};
            frame.gpr[0] = i;
            frame.gpr[1] = 7;
            const auto result = listeners ? core.call_ex(7, 1, &frame, INT32_MAX, KILN_GF_CALL_EX_DOWNSTREAM)
                                          : core.call(7, 1, &frame);
            require_measure(result == KILN_OK && frame.rax == i + expected, "v1 action outcome");
            return static_cast<uint32_t>(frame.rax);
        };
        time_calls(1024, work);
        const auto cost = time_calls(n, work);
        require_measure(cost.locks == 0, "v1 steady-state mutex count");
        require_measure(visits.original == (tap || cancelled ? 0u : n), "v1 action original");
        require_measure(visits.notified == n * listeners, "v1 action links");
        require_measure(visits.sum == (listeners + (tap || cancelled ? 0ull : 1ull)) * n * (n + 1) / 2,
                        "v1 action payloads");
        write_cost(name, "tick", 1, listeners, listeners ? 2 : 1, 0, n, cost);
    };
    auto attach = [&](uint32_t phase, KilnGameFuncFn fn) {
        KilnGameFuncSubDesc spec{};
        spec.size = sizeof(spec);
        spec.func_id = 1;
        spec.phase = phase;
        spec.flags = checked;
        KilnHandle ticket{};
        require_measure(core.subscribe(8, &spec, fn, &core, &ticket) == KILN_OK && ticket, "v1 action subscribe");
        return ticket;
    };
    auto close = [&](KilnHandle ticket) {
        require_measure(core.unsubscribe(ticket) == KILN_OK, "v1 action unsubscribe");
    };
    auto count = [](KilnGameFuncCall* call, void* user) {
        if (measure_notify(user, static_cast<uint32_t>(call->frame->gpr[0])) != 1) throw 1;
    };
    auto edit = [](KilnGameFuncCall* call, void* user) {
        ++call->frame->gpr[1];
        if (measure_notify(user, static_cast<uint32_t>(call->frame->gpr[0])) != 1) throw 1;
    };
    auto cancel = [](KilnGameFuncCall* call, void* user) {
        call->flags |= KILN_GF_CALL_CANCELLED;
        call->frame->rax = call->frame->gpr[0] + 99;
        if (measure_notify(user, static_cast<uint32_t>(call->frame->gpr[0])) != 1) throw 1;
    };
    auto replace = [](KilnGameFuncCall* call, void* user) {
        if (static_cast<GameFunctionsCore*>(user)->call_original(call) != KILN_OK) throw 1;
        ++call->frame->rax;
        if (measure_notify(user, static_cast<uint32_t>(call->frame->gpr[0])) != 1) throw 1;
    };
    run("bound-call", 7, 0);
    auto ticket = attach(KILN_GF_PHASE_BEFORE, count);
    run("call-before", 7, 1);
    close(ticket);
    auto ending = attach(KILN_GF_PHASE_AFTER, count);
    run("call-after", 7, 1);
    ticket = attach(KILN_GF_PHASE_BEFORE, count);
    run("call-pair", 7, 2);
    close(ticket);
    close(ending);
    ticket = attach(KILN_GF_PHASE_BEFORE, edit);
    run("call-edit", 8, 1);
    close(ticket);
    ticket = attach(KILN_GF_PHASE_BEFORE, cancel);
    run("call-cancel", 99, 1, true);
    close(ticket);
    ticket = attach(KILN_GF_PHASE_OVERRIDE, replace);
    run("call-original", 8, 1);
    close(ticket);
    for (bool change : {false, true}) {
        KilnGameFuncTapDesc spec{};
        spec.size = sizeof(spec);
        spec.func_id = 1;
        spec.mode = change ? KILN_GF_TAP_MODIFY : KILN_GF_TAP_OBSERVE;
        spec.flags = checked;
        auto sample = [](KilnRegisters* regs, uintptr_t, void* user) {
            if (*static_cast<const bool*>(user)) ++regs->rdx;
            if (measure_notify(user, static_cast<uint32_t>(regs->rcx)) != 1) throw 1;
        };
        require_measure(core.subscribe_tap(8, &spec, sample, &change, &ticket) == KILN_OK, "v1 tap subscribe");
        run(change ? "tap-edit" : "tap-observe", change ? 8 : 7, 1, false, true);
        close(ticket);
    }
}
