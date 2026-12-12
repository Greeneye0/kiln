// SPDX-License-Identifier: MIT
// Real EMF program registration, hook thunks and component lookup with fake kiln.types and a client job.
// Only api_game_build (discarded at link time) needs these PE header declarations.
#include <windows.h>
constexpr unsigned GET_MODULE_HANDLE_EX_FLAG_PIN = 1;
inline HMODULE GetModuleHandleW(LPCWSTR) { return nullptr; }
struct IMAGE_DOS_HEADER { int e_lfanew; };
struct IMAGE_NT_HEADERS64 { struct { unsigned NumberOfSections; } FileHeader; };
struct Section { char Name[8]; unsigned VirtualAddress; struct { unsigned VirtualSize; } Misc; };
inline const Section* IMAGE_FIRST_SECTION(const IMAGE_NT_HEADERS64*) { return nullptr; }
#include "../src/api_core.cpp"
#include <thread>

namespace kemf {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
uint32_t g_side = KILN_SIDE_CLIENT;
Services S;
thread_local Context t_ctx;
static Mod mod;
static const void* component_address;
static int component_copies;
Mod* caller_mod(const void*) { return &mod; }
void unsupported(const Mod*, const char*, const char*) {}
void refuse(const Mod*, const char*, const char*, bool) {}
void logf(int, const char*, ...) {}
void mod_logf(const Mod*, int, const char*, ...) {}
std::string format(const char*, ...) { return {}; }
uint64_t qpc_ns() { return 0; }
void account(Mod*, uint64_t) {}
bool guarded(Mod*, const char*, ThunkFn f, void* p) {
    try { f(p); return true; } catch (...) { return false; }
}
bool seh_copy(void* dst, const void* src, size_t n) {
    if (!src) return false;
    if (src == component_address) ++component_copies;
    std::memcpy(dst, src, n);
    return true;
}
bool seh_read_u8(uintptr_t p, uint8_t* out) { return seh_copy(out, reinterpret_cast<void*>(p), sizeof *out); }
bool seh_read_u64(uintptr_t p, uint64_t* out) { return seh_copy(out, reinterpret_cast<void*>(p), sizeof *out); }
}  // namespace kemf

using namespace kemf;
namespace {
int checks, failed;
#define CHECK(x) do { ++checks; if (!(x)) { ++failed; std::fprintf(stderr, "FAIL %d: %s\n", __LINE__, #x); } } while (0)
struct World { char prefix[32]; struct { uint8_t kind; } storage; };
World client{{}, {KILN_WORLD_CLIENT}}, old{{}, {KILN_WORLD_CLIENT}}, prediction{{}, {KILN_WORLD_PREDICTION}};
struct Job { void* storage; } job{&client.storage}, wrong{&prediction.storage}, gone{&old.storage};
struct Ctx { Job* job; unsigned index; } context{&job, 9}, other{&wrong, 42}, stale{&gone, 0}, empty{};
auto* w = reinterpret_cast<EmfWorld*>(&client);
uint32_t id = 42, hash = 123, component = 456;
bool is_main = false, fail_session = false, retire_during_lookup = false;
KilnSessionInfo session{};
KilnSystemHookFn before, after;
void* userdata;
int calls, callbacks;

void read(EmfWorld* world, bool allowed) {
    uint64_t size = 1234;
    void* p = api_get_component(world, hash, id, &size);
    CHECK(p == (allowed ? &component : nullptr));
    CHECK(size == (allowed ? sizeof component : 0));
}
void hook(void* ctx, void*) {
    ++callbacks;
    CHECK(!t_ctx.world_cb);
    if (ctx != &context || fail_session || !session.lifecycle || !session.worlds[KILN_WORLD_CLIENT] ||
        client.storage.kind != KILN_WORLD_CLIENT) {
        read(w, false);
        return;
    }
    CHECK(!on_thread_of(w)); // no permission to scan entities or run full world callbacks here
    read(api_client_world(), true);
    CHECK(t_ctx.diff && t_ctx.diff->tracked() == 1);
    read(reinterpret_cast<EmfWorld*>(&old), false);
    read(reinterpret_cast<EmfWorld*>(&prediction), false);
    {
        ContextScope nested(&mod, nullptr, false);
        read(w, false);
    }
    before(&other, userdata);
    read(w, true); // the outer program resumes
    ++session.sessions[KILN_WORLD_CLIENT]; // a new world at the same address
    read(w, false);
    --session.sessions[KILN_WORLD_CLIENT];
    retire_during_lookup = true;
    read(w, false);
}
void fault(void*, void*) { read(w, true); throw 1; }
}  // namespace

int main() {
    KilnApi host{};
    host.size = sizeof host;
    static KilnTypesApi types{};
    types.header = {sizeof types, KILN_TYPES_VERSION};
    types.system_find = [](KilnStr) { return 0; };
    types.system_hook = [](KilnOwner, uint32_t, KilnSystemHookFn pre, KilnSystemHookFn post,
                            void* user, KilnHandle* h) -> KilnResult {
        before = pre; after = post; userdata = user; *h = 1;
        return KILN_OK;
    };
    types.system_release_owner = [](KilnOwner) -> KilnResult { return KILN_OK; };
    host.service = [](KilnStr name, uint32_t) -> const void* { return sv(name) == KILN_TYPES_SERVICE ? &types : nullptr; };
    host.constant = [](KilnStr n, int64_t* out) -> KilnResult {
        if (sv(n) == "world.storage") *out = offsetof(World, storage);
        else if (sv(n) == "storage.kind") *out = 0;
        else if (sv(n) == "world/ctx.index") *out = offsetof(Ctx, index);
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    host.world = [](uint32_t k) { return session.worlds[k]; };
    host.on_world_thread = [](uint32_t k) { return is_main && k == KILN_WORLD_CLIENT; };
    host.session = [](KilnSessionInfo* out) -> KilnResult {
        if (fail_session) return KILN_ERR_UNAVAILABLE;
        *out = session;
        return KILN_OK;
    };
    session.side = KILN_SIDE_CLIENT;
    session.lifecycle = 1;
    session.sessions[KILN_WORLD_CLIENT] = 7;
    session.worlds[KILN_WORLD_CLIENT] = reinterpret_cast<uintptr_t>(w);
    session.worlds[KILN_WORLD_PREDICTION] = reinterpret_cast<uintptr_t>(&prediction);
    g_api = &host;
    KilnGateFunctionsApi functions{};
    functions.header.size = sizeof functions;
    functions.state = [](uint32_t key) {
        return key == gf::world::getComponent::kStableId ? KILN_GF_STATE_RESOLVED : KILN_GF_STATE_UNRESOLVED;
    };
    functions.call = [](KilnOwner owner, uint32_t key, KilnCallFrame* f) -> KilnResult {
        ++calls;
        CHECK(owner == g_owner && key == gf::world::getComponent::kStableId);
        CHECK((gf::detail::read_arg<void*, 1>(f) == w && gf::detail::read_arg<uint32_t, 2>(f) == hash &&
               gf::detail::read_arg<uint32_t, 3>(f) == id));
        auto* out = static_cast<Slice*>(gf::detail::read_arg<void*, 0>(f));
        *out = {&component, sizeof component};
        gf::detail::write_ret(f, static_cast<void*>(out));
        if (retire_during_lookup) {
            retire_during_lookup = false;
            ++session.sessions[KILN_WORLD_CLIENT];
        }
        return KILN_OK;
    };
    gf::bind(&functions);
    component_address = &component;
    g_diff_begin = &diff_begin;
    g_diff_end = &diff_end;
    CHECK(api_hook_program("example", &hook, &hook, nullptr));
    std::thread worker([] {
        read(w, false);
        before(&context, userdata);
        after(&context, userdata);
        before(&stale, userdata);
        before(&empty, userdata);
        before(nullptr, userdata);
        fail_session = true;
        before(&context, userdata);
        fail_session = false;
        session.lifecycle = 0;
        before(&context, userdata);
        session.lifecycle = 1;
        client.storage.kind = KILN_WORLD_PREDICTION;
        before(&context, userdata);
        client.storage.kind = KILN_WORLD_CLIENT;
        session.worlds[KILN_WORLD_CLIENT] = 0;
        after(&context, userdata);
        session.worlds[KILN_WORLD_CLIENT] = reinterpret_cast<uintptr_t>(w);
        read(w, false);
        CHECK(calls == 6 && callbacks == 11);
        CHECK(component_copies == 2); // no second read of a previous session's memory at callback exit
        CHECK(context.index == 9 && other.index == 42 && !t_ctx.mod);
    });
    worker.join();
    // Prediction and the client share their stepping thread. A hook running there still needs
    // the job's own live client slice before it can borrow the client world.
    is_main = true;
    before(&other, userdata);
    after(&stale, userdata);
    session.lifecycle = 0;
    before(&context, userdata);
    session.lifecycle = 1;
    CHECK(calls == 6 && callbacks == 14);
    is_main = false;
    program_hooks_shutdown();
    CHECK(api_hook_program("example", &fault, nullptr, nullptr));
    before(&context, userdata);
    before(&context, userdata); // faulted callback is retired
    read(w, false);
    CHECK(calls == 7 && !t_ctx.mod);
    CHECK(component_copies == 4); // live session still compares the change when the callback faults
    is_main = true;
    read(w, true);
    program_hooks_shutdown();
    gf::bind(nullptr);
    std::printf("program component: %d checks, %d failed\n", checks, failed);
    return failed != 0;
}
