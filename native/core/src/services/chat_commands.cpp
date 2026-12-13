// SPDX-License-Identifier: MIT
#include "chat_commands_registry.h"
#include "../api.h"
#include "../guard.h"
#include "../registry.h"
#include "../tick.h"
#include "service.h"
namespace kiln::chat_commands {
namespace {
Registry registry;
KilnResult KILN_CALL set(KilnOwner owner, const KilnChatCommandSpec* s, KilnChatCommandFn fn, void* user) {
    try {
        if (!owner) return KILN_ERR_INVALID_ARGUMENT;
        if (!reg::owner_alive(owner)) return KILN_ERR_REVOKED;
        const auto rc = registry.set(owner, reg::owner_name(owner), s, fn, user);
        if (!reg::owner_alive(owner)) { registry.retire(owner); return KILN_ERR_REVOKED; }
        return rc;
    } catch (...) { return KILN_ERR_INTERNAL; }
}
KilnResult KILN_CALL remove(KilnOwner owner, KilnStr name) {
    try {
        if (!owner) return KILN_ERR_INVALID_ARGUMENT;
        if (!reg::owner_alive(owner)) return KILN_ERR_REVOKED;
        return registry.remove(owner, name);
    } catch (...) { return KILN_ERR_INTERNAL; }
}
KilnResult KILN_CALL visit(KilnChatCommandVisitFn fn, void* user, uint64_t* revision) {
    if (!revision) return KILN_ERR_INVALID_ARGUMENT;
    try {
        if (!fn) { *revision = registry.revision(); return KILN_OK; }
        auto entries = registry.snapshot(revision);
        for (const auto& e : entries) {
            KilnChatCommandDeclaration d{sizeof d, e->flags, e->owner, str(e->owner_id), str(e->name), str(e->description), str(e->usage)};
            struct Call { KilnChatCommandVisitFn fn; const KilnChatCommandDeclaration* d; void* user; } c{fn, &d, user};
            unsigned long code = 0;
            if (!guard::task([](void* p) { auto& c = *static_cast<Call*>(p); c.fn(c.d, c.user); }, &c, &code)) return KILN_ERR_INTERNAL;
        }
        return KILN_OK;
    } catch (...) { return KILN_ERR_INTERNAL; }
}
KilnResult KILN_CALL dispatch(KilnOwner owner, KilnStr name, const KilnChatCommandRequest* request,
                              KilnChatCommandReplyFn reply, void* reply_user) {
    if (!owner || !name_ok(name) || !reply || !request || request->size < sizeof *request ||
        request->source > KILN_CHAT_COMMAND_SOURCE_REMOTE || (!request->args.ptr && request->args.len)) return KILN_ERR_INVALID_ARGUMENT;
    if (!api()->world(KILN_WORLD_SERVER)) return KILN_ERR_UNAVAILABLE;
    if (!tick::on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    try {
        if (!reg::owner_alive(owner)) return KILN_ERR_REVOKED;
        const auto e = registry.find(owner, name);
        if (!e || !e->live) return KILN_ERR_NOT_FOUND;
        // The owner sees the declared spelling of its command, whatever case the caller typed.
        KilnChatCommandRequest r = *request;
        r.name = str(e->name);
        struct Call { const Entry* e; const KilnChatCommandRequest* r; KilnChatCommandReplyFn reply; void* reply_user; } c{e.get(), &r, reply, reply_user};
        unsigned long code = 0;
        if (!guard::task([](void* p) { auto& c = *static_cast<Call*>(p); c.e->fn(c.r, c.reply, c.reply_user, c.e->user); }, &c, &code)) {
            registry.fault(e); return KILN_ERR_INTERNAL;
        }
        return KILN_OK;
    } catch (...) { return KILN_ERR_INTERNAL; }
}
bool init() {
    const auto owner = reg::owner_create("kiln.chat.commands");
    return reg::add_owner_retiring(owner, [](KilnOwner retiring, void*) { registry.retire(retiring); }, nullptr, nullptr) == KILN_OK;
}
const KilnChatCommandsApi table{{sizeof(KilnChatCommandsApi), KILN_CHAT_COMMANDS_VERSION}, set, remove, visit, dispatch};
}
}
KILN_SERVICE(chat_commands, KILN_CHAT_COMMANDS_SERVICE, KILN_CHAT_COMMANDS_VERSION, &kiln::chat_commands::table, &kiln::chat_commands::init);
