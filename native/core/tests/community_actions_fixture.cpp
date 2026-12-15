// SPDX-License-Identifier: MIT
// An in-process synthetic driver for the optional C# qualification suite. No exports
// from this file are linked into a Kiln service or available to an installed mod.
#include "services/community_site.h"
#include <cstddef>

namespace {
using Site = kiln::gate::CommunitySite;
struct Packet {
    uint32_t size, version;
    uint64_t original;
    uint32_t item, amount, flags, value, cancel, reserved;
};
struct Callbacks {
    uint32_t size, version;
    void* context;
    int32_t (*enter)(void*);
    void (*exit)(void*);
    void (*release)(void*);
    void (*disabled)(void*);
    int32_t (*invoke)(void*, Packet*);
};
static_assert(sizeof(Packet) == 40 && offsetof(Packet, original) == 8 && offsetof(Packet, cancel) == 32);
static_assert(sizeof(Callbacks) == 56 && offsetof(Callbacks, invoke) == 48);
struct Driver {
    unsigned originals{}, faults{};
    bool unwind{};
    Site site;
    Driver(uint32_t modes) : site(this, action, fault, modes) {}
    static uint32_t action(void* user, Site::Input args) {
        auto& self = *static_cast<Driver*>(user);
        ++self.originals;
        if (self.unwind) throw args.item;
        return args.item + args.amount;
    }
    static void fault(void* ctx, KilnOwner, unsigned) { ++static_cast<Driver*>(ctx)->faults; }
};
struct Bridge {
    Callbacks hooks;
    static Bridge& from(void* ctx) { return *static_cast<Bridge*>(ctx); }
    static bool enter(void* ctx) noexcept {
        auto& fn = from(ctx).hooks;
        return fn.enter(fn.context) == 1;
    }
    static void exit(void* ctx) noexcept { auto& fn = from(ctx).hooks; fn.exit(fn.context); }
    static void release(void* ctx) noexcept {
        std::unique_ptr<Bridge> owned(static_cast<Bridge*>(ctx));
        owned->hooks.release(owned->hooks.context);
    }
    static void disable(void* ctx) { auto& fn = from(ctx).hooks; fn.disabled(fn.context); }
    Site::Lease lease() { return {this, enter, exit, release}; }
    int32_t send(Packet& packet) {
        return hooks.invoke(hooks.context, &packet) == 1 && packet.size == sizeof(Packet) &&
               packet.version == 1 && packet.reserved == 0;
    }
    static int32_t before(void* ctx, Site::Edit* edit) {
        Packet p{sizeof(Packet), 1, 0, edit->input.item, edit->input.amount, 0, 0, 0, 0};
        if (!from(ctx).send(p) || p.original || p.flags) return 0;
        *edit = {{p.item, p.amount}, p.cancel, p.value};
        return 1;
    }
    static int32_t finish(void* ctx, const Site::Outcome* view) {
        Packet p{sizeof(Packet), 1, 0, view->input.item, view->input.amount, view->flags, view->value, 0, 0};
        return from(ctx).send(p);
    }
    static int32_t replace(void* ctx, Site::Input input, KilnHandle token, uint32_t* result) {
        Packet p{sizeof(Packet), 1, token, input.item, input.amount, 0, 0, 0, 0};
        if (!from(ctx).send(p)) return 0;
        *result = p.value;
        return 1;
    }
    static int32_t tap(void* ctx, Site::Input input, uint32_t* amount) {
        Packet p{sizeof(Packet), 1, 0, input.item, input.amount, 0, 0, 0, 0};
        if (!from(ctx).send(p) || p.item != input.item) return 0;
        if (amount) *amount = p.amount;
        return 1;
    }
    static bool valid(const Callbacks* cb) {
        return cb && cb->size >= sizeof(Callbacks) && cb->version == 1 && cb->context && cb->enter && cb->exit &&
               cb->release && cb->disabled && cb->invoke;
    }
};
}

extern "C" {
Driver* action_fixture_make(uint32_t modes) {
    try { return new Driver(modes); } catch (...) { return nullptr; }
}
void action_fixture_drop(Driver* d) { delete d; }
unsigned action_fixture_originals(Driver* d) { return d->originals; }
unsigned action_fixture_faults(Driver* d) { return d->faults; }
uint64_t action_fixture_publish(Driver* d) { return d->site.publish(); }
int32_t action_fixture_close(Driver* d, uint64_t owner, uint64_t ticket) { return d->site.close(owner, ticket); }
int32_t action_fixture_ready(Driver* d, uint64_t owner, uint64_t ticket) { return d->site.ready(owner, ticket); }
uint64_t action_fixture_stage(Driver* d, uint64_t owner, uint32_t mode, int32_t priority,
                              const Callbacks* cb, const Callbacks* cleanup) {
    if (!Bridge::valid(cb) || (cleanup && (!Bridge::valid(cleanup) || !(mode & KILN_GF_MODE_BEFORE)))) return 0;
    auto handler = std::make_unique<Bridge>(*cb);
    auto right = handler->lease();
    KilnHandle result = 0;
    if (mode == KILN_GF_MODE_CALL) result = d->site.stage_call(owner, right);
    else if (mode == Site::observe_amount || mode == (Site::observe_amount | Site::edit_amount))
        result = d->site.stage_tap(owner, priority, right, Bridge::tap, mode & Site::edit_amount, Bridge::disable);
    else {
        Site::Handler spec{right, Bridge::disable, nullptr, nullptr, mode};
        if (mode == KILN_GF_MODE_OVERRIDE) spec.replace = Bridge::replace;
        else if (mode & KILN_GF_MODE_BEFORE) spec.before = Bridge::before;
        else spec.finish = Bridge::finish;
        if (cleanup) {
            auto other = std::make_unique<Bridge>(*cleanup);
            result = d->site.stage_pair(owner, priority, spec,
                {other->lease(), nullptr, nullptr, Bridge::finish, KILN_GF_MODE_AFTER});
            if (result) other.release();
        } else result = d->site.stage_handler(owner, priority, spec);
    }
    if (result) handler.release();
    return result;
}
uint32_t action_fixture_run(Driver* d, uint64_t owner, uint64_t key, uint32_t operation,
                            uint32_t item, uint32_t amount, uint32_t* value) {
    *value = 0;
    try {
        Site::Result result{Site::Status::Invalid};
        if (operation == 1) result = d->site.original(owner, key);
        else if (operation == 2) result = d->site.sample({item, amount});
        else if (operation == 0 || operation == 3) {
            d->unwind = operation == 3;
            result = d->site.call(owner, key, {item, amount});
        }
        *value = result.value;
        return static_cast<uint32_t>(result.status);
    } catch (uint32_t) { return 100; }
    catch (...) { return 101; }
}
}
