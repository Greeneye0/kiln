// SPDX-License-Identifier: MIT
// Production service entry points, registry and fault boundary over fake core facilities.
#include "../src/services/chat_commands.cpp"
#include <cassert>
#include <cstdio>
#include <stdexcept>
static bool live = true, thread_ok = true, has_world = true;
static kiln::reg::OwnerRetiringFn retire_fn;
namespace kiln {
static KilnApi fake_api{};
const KilnApi* api() { return &fake_api; }
namespace svc { Registrar::Registrar(Service*) {} }
namespace reg {
KilnOwner owner_create(std::string_view) { return 999; }
bool owner_alive(KilnOwner) { return live; }
std::string owner_name(KilnOwner o) { return "emf:" + std::to_string(o); }
KilnResult add_owner_retiring(KilnOwner, OwnerRetiringFn fn, void*, KilnHandle*) { retire_fn = fn; return KILN_OK; }
}
namespace tick { bool on_tick_thread() { return thread_ok; } }
namespace guard {
bool task(KilnTaskFn fn, void* user, unsigned long*) { try { fn(user); return true; } catch (...) { return false; } }
}
}
static int checks, calls, replies;
static std::string last_name, last_args;
static uint32_t last_flags_kind;
#define CHECK(x) do { ++checks; assert(x); } while (0)
static void KILN_CALL on_reply(const KilnChatCommandReply* r, void* user) {
    ++replies; last_flags_kind = r->kind; CHECK(user == reinterpret_cast<void*>(0x55)); CHECK(r->size == sizeof *r);
}
static void KILN_CALL cb(const KilnChatCommandRequest* r, KilnChatCommandReplyFn reply, void* reply_user, void*) {
    ++calls;
    last_name.assign(r->name.ptr, r->name.len); last_args.assign(r->args.ptr, r->args.len);
    KilnChatCommandReply line{sizeof line, KILN_CHAT_COMMAND_REPLY_LINE, {"hi", 2}};
    reply(&line, reply_user);
    KilnChatCommandReply done{sizeof done, KILN_CHAT_COMMAND_REPLY_DONE, {nullptr, 0}};
    reply(&done, reply_user);
}
static std::string view(KilnStr s) { return s.ptr ? std::string(s.ptr, s.len) : std::string(); }
int main() {
    using namespace kiln::chat_commands;
    kiln::fake_api.world = [](uint32_t kind) -> uintptr_t { return has_world && kind == KILN_WORLD_SERVER ? 0x1000 : 0; };
    CHECK(init() && retire_fn);
    CHECK(sizeof(KilnChatCommandSpec) == 56 && sizeof(KilnChatCommandDeclaration) == 80);
    CHECK(sizeof(KilnChatCommandRequest) == 56 && sizeof(KilnChatCommandReply) == 24 && sizeof(KilnChatCommandsApi) == 40);
    KilnChatCommandSpec spec{sizeof spec, KILN_CHAT_COMMAND_PLAYERS, {"Heal", 4}, {"heals you", 9}, {"<amount>", 8}};
    CHECK(table.set(7, &spec, cb, nullptr) == KILN_OK);
    CHECK(table.set(8, &spec, cb, nullptr) == KILN_OK); // another owner may declare the same name: Kiln.Chat decides
    KilnChatCommandRequest req{sizeof req, KILN_CHAT_COMMAND_SOURCE_PLAYER, 42, 1, 9, {"heal", 4}, {"10 now", 6}};
    CHECK(table.dispatch(7, spec.name, &req, on_reply, reinterpret_cast<void*>(0x55)) == KILN_OK);
    CHECK(calls == 1 && replies == 2 && last_flags_kind == KILN_CHAT_COMMAND_REPLY_DONE);
    CHECK(last_name == "Heal" && last_args == "10 now"); // the declared spelling reaches the owner; the typed one finds it
    KilnStr typed{"hEAL", 4};
    CHECK(table.dispatch(7, typed, &req, on_reply, reinterpret_cast<void*>(0x55)) == KILN_OK && calls == 2);
    thread_ok = false; CHECK(table.dispatch(7, spec.name, &req, on_reply, nullptr) == KILN_ERR_WRONG_THREAD); thread_ok = true;
    has_world = false; CHECK(table.dispatch(7, spec.name, &req, on_reply, nullptr) == KILN_ERR_UNAVAILABLE); has_world = true;
    CHECK(table.dispatch(7, spec.name, &req, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(table.dispatch(7, spec.name, nullptr, on_reply, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    req.source = 3; CHECK(table.dispatch(7, spec.name, &req, on_reply, nullptr) == KILN_ERR_INVALID_ARGUMENT); req.source = 1;
    req.size = 8; CHECK(table.dispatch(7, spec.name, &req, on_reply, nullptr) == KILN_ERR_INVALID_ARGUMENT); req.size = sizeof req;
    CHECK(table.dispatch(9, spec.name, &req, on_reply, nullptr) == KILN_ERR_NOT_FOUND);
    CHECK(calls == 2);
    // bad specs
    KilnChatCommandSpec bad = spec;
    bad.name = {"two words", 9}; CHECK(table.set(7, &bad, cb, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    bad.name = {"", 0}; CHECK(table.set(7, &bad, cb, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    bad = spec; bad.flags = 2; CHECK(table.set(7, &bad, cb, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    bad = spec; bad.size = 8; CHECK(table.set(7, &bad, cb, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(table.set(7, &spec, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(table.set(7, nullptr, cb, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(table.set(0, &spec, cb, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    // visit: a snapshot with owner, spelling, flags, texts; the visitor may remove while it runs
    uint64_t rev = 0, rev2 = 0;
    CHECK(table.visit(nullptr, nullptr, &rev) == KILN_OK && rev > 0);
    CHECK(table.visit(nullptr, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    static int seen;
    seen = 0;
    CHECK(table.visit([](const KilnChatCommandDeclaration* d, void*) {
        ++seen;
        CHECK(d->size == sizeof *d && view(d->name) == "Heal" && view(d->description) == "heals you" && view(d->usage) == "<amount>");
        CHECK(d->flags == KILN_CHAT_COMMAND_PLAYERS && view(d->owner_id) == "emf:" + std::to_string(d->owner));
        if (d->owner == 7) {
            CHECK(table.remove(d->owner, d->name) == KILN_OK); // callback is outside the lock, snapshot strings remain valid
            CHECK(view(d->name) == "Heal");
        }
    }, nullptr, &rev2) == KILN_OK && seen == 2 && rev2 == rev);
    CHECK(table.visit(nullptr, nullptr, &rev2) == KILN_OK && rev2 > rev);
    CHECK(table.dispatch(7, spec.name, &req, on_reply, nullptr) == KILN_ERR_NOT_FOUND);
    CHECK(table.remove(7, spec.name) == KILN_ERR_NOT_FOUND);
    // replacing keeps one command and bumps the revision; an empty description and usage are empty, never null text
    KilnChatCommandSpec plain{sizeof plain, 0, {"heal", 4}, {nullptr, 0}, {nullptr, 0}};
    CHECK(table.set(8, &plain, cb, nullptr) == KILN_OK);
    seen = 0;
    CHECK(table.visit([](const KilnChatCommandDeclaration* d, void*) {
        ++seen; CHECK(d->flags == 0 && view(d->name) == "heal" && d->description.len == 0 && d->usage.len == 0);
    }, nullptr, &rev) == KILN_OK && seen == 1);
    // a fault removes only that registration
    CHECK(table.set(7, &spec, [](const KilnChatCommandRequest*, KilnChatCommandReplyFn, void*, void*) { throw std::runtime_error("fault"); }, nullptr) == KILN_OK);
    CHECK(table.dispatch(7, spec.name, &req, on_reply, nullptr) == KILN_ERR_INTERNAL);
    CHECK(table.dispatch(7, spec.name, &req, on_reply, nullptr) == KILN_ERR_NOT_FOUND);
    CHECK(table.dispatch(8, spec.name, &req, on_reply, reinterpret_cast<void*>(0x55)) == KILN_OK);
    // Replacing a command inside an active dispatch leaves its argument strings
    // valid. A subsequent fault belongs to the old registration alone.
    CHECK(table.set(7, &spec, [](const KilnChatCommandRequest* r, KilnChatCommandReplyFn, void*, void* user) {
        const auto* replacement = static_cast<const KilnChatCommandSpec*>(user);
        CHECK(table.set(7, replacement, cb, nullptr) == KILN_OK);
        CHECK(view(r->name) == "Heal");
        throw std::runtime_error("fault after replacement");
    }, &plain) == KILN_OK);
    CHECK(table.dispatch(7, spec.name, &req, on_reply, nullptr) == KILN_ERR_INTERNAL);
    CHECK(table.dispatch(7, spec.name, &req, on_reply, reinterpret_cast<void*>(0x55)) == KILN_OK);
    CHECK(last_name == "heal");
    // owner retirement
    CHECK(table.set(7, &spec, cb, nullptr) == KILN_OK);
    table.visit(nullptr, nullptr, &rev);
    retire_fn(8, nullptr);
    CHECK(table.dispatch(8, spec.name, &req, on_reply, nullptr) == KILN_ERR_NOT_FOUND);
    CHECK(table.dispatch(7, spec.name, &req, on_reply, reinterpret_cast<void*>(0x55)) == KILN_OK);
    table.visit(nullptr, nullptr, &rev2); CHECK(rev2 > rev);
    live = false;
    CHECK(table.set(7, &spec, cb, nullptr) == KILN_ERR_REVOKED);
    CHECK(table.remove(7, spec.name) == KILN_ERR_REVOKED);
    CHECK(table.dispatch(7, spec.name, &req, on_reply, nullptr) == KILN_ERR_REVOKED);
    std::printf("chat_commands_test: %d checks, 0 failures\n", checks);
}
