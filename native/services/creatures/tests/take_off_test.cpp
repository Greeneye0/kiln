// SPDX-License-Identifier: MIT
// The take-off of circle orders (program.cpp, kiln_creatures_take_off): keen::ecs::StartFlyingEvent, resolved at runtime from a
// shifted reflection layout. 1.0 has this test in noise_test.cpp, beside the noises this release doesn't have.
#include "../program.cpp"

#include <cstdarg>
#include <cstdio>
#include <string>
#include <vector>

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 0;
Layout L;
Fns fn;
Features F;

std::vector<std::string> g_logs;
void logf(int, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    g_logs.emplace_back(buf);
}
int64_t m_to_fixed(double m) { return static_cast<int64_t>(m * 4294967296.0); }
void motion_emit(const std::function<bool(const KilnNpcCommand&)>&) {}
bool marks_pending() { return false; }
void mark_snapshot(std::unordered_map<KilnEntity, uint32_t>* out) { out->clear(); }
void mark_done(const std::vector<KilnEntity>&, uint32_t) {}
void marks_clear() {}

bool g_refl_take_off = true;

bool type_info(std::string_view qname, TypeInfo* out, std::string* err) {
    if (qname == "keen::ecs::StartFlyingEvent" && g_refl_take_off) {
        out->qname = std::string(qname);
        out->size = 24;
        out->record = 4;
        return true;
    }
    *err = "unknown type";
    return false;
}

bool field_layout(const TypeInfo& t, std::string_view name, uint32_t* offset, uint32_t* size) {
    if (t.qname == "keen::ecs::StartFlyingEvent") {
        *offset = 12;
        *size = 4;
        return name == "targetId";
    }
    return false;
}
}  // namespace kcr

namespace {
using namespace kcr;
int checks = 0, failures = 0;
#define CHECK(c) do { ++checks; if (!(c)) { ++failures; std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); } } while (0)

uint32_t g_program_state = KILN_PROGRAM_ACTIVE;
KilnResult KILN_CALL fake_program_info(KilnHandle, KilnWorldProgramInfo* out) {
    out->state = g_program_state;
    return KILN_OK;
}

struct EmittedEvent {
    uint32_t hash = 0;
    uint32_t size = 0;
    std::vector<uint8_t> bytes;
};
std::vector<EmittedEvent> g_emitted;
int64_t g_prog_time = 9876543210LL;

KilnResult KILN_CALL fake_gf_call(KilnOwner, uint32_t id, KilnCallFrame* f) {
    namespace gf = kiln::gate::functions;
    if (id == gf::gameplay::jobEventBuffer::kStableId) {
        gf::detail::write_ret<void*>(f, reinterpret_cast<void*>(0xBEEF));
        return KILN_OK;
    }
    if (id == gf::gameplay::jobProgramId::kStableId) {
        gf::detail::write_ret<uint16_t>(f, 7u);
        return KILN_OK;
    }
    if (id == gf::gameplay::emitEvent::kStableId) {
        const uint32_t h = gf::detail::read_arg<uint32_t, 1>(f);
        const uint32_t sz = gf::detail::read_arg<uint32_t, 2>(f);
        EmittedEvent ev;
        ev.hash = h;
        ev.size = sz;
        ev.bytes.assign(sz, 0xCC);
        g_emitted.push_back(std::move(ev));
        gf::detail::write_ret<void*>(f, g_emitted.back().bytes.data());
        return KILN_OK;
    }
    if (id == gf::gameplay::programTime::kStableId) {
        int64_t* dst = gf::detail::read_arg<int64_t*, 1>(f);
        if (dst) *dst = g_prog_time;
        return KILN_OK;
    }
    return KILN_ERR_UNAVAILABLE;
}

// The take-off of circle orders: one StartFlyingEvent per creature and step, where the build's reflection puts the target;
// nothing on a step without one, and nothing across worlds.
void test_take_off() {
    g_logs.clear();
    g_take_off_slot = 1;
    alignas(16) uint64_t iter[8] = {0, 0x5678, 0, 0, 0, 0, 0, 0};
    auto run = [&] { take_off_each(nullptr, iter, 0, nullptr); };
    g_refl_take_off = false;
    CHECK(!program_take_off_active() && !program_take_off_active());
    CHECK(g_logs.size() == 1 && g_logs[0].find("StartFlyingEvent") != std::string::npos);  // said once
    g_refl_take_off = true;
    g_take_off_tried = false;
    CHECK(program_take_off_active());
    run();
    CHECK(g_emitted.empty());
    program_take_off(42);
    program_take_off(43);
    program_take_off(42);
    run();
    run();
    CHECK(g_emitted.size() == 2);
    for (size_t i = 0; i < g_emitted.size(); ++i) {
        const auto& ev = g_emitted[i];
        int64_t at = 0;
        uint32_t rest = 1, target = 0, tail = 1;
        std::memcpy(&at, ev.bytes.data(), 8);
        std::memcpy(&rest, ev.bytes.data() + 8, 4);
        std::memcpy(&target, ev.bytes.data() + 12, 4);
        std::memcpy(&tail, ev.bytes.data() + 16, 4);
        CHECK(ev.hash == 0xabdb7892u && ev.size == 24 && at == g_prog_time && rest == 0 && target == 42 + i && tail == 0);
    }
    g_emitted.clear();
    program_take_off(42);
    KilnWorldEvent stop{};
    stop.size = sizeof stop;
    stop.event = KILN_WORLD_STOPPING;
    stop.kind = KILN_WORLD_SERVER;
    world_event(&stop, nullptr);
    run();
    CHECK(g_emitted.empty());
    g_program_state = KILN_PROGRAM_REFUSED;
    CHECK(!program_take_off_active());
    g_program_state = KILN_PROGRAM_ACTIVE;
}

}  // namespace

int main() {
    static KilnWorldApi world_api{};
    world_api.header = {sizeof world_api, KILN_WORLD_VERSION};
    world_api.program_info = &fake_program_info;
    W = &world_api;
    static KilnGateFunctionsApi gf_api{};
    gf_api.header = {sizeof gf_api, KILN_GATE_FUNCTIONS_VERSION};
    gf_api.call = &fake_gf_call;
    kiln::gate::functions::detail::g_api.store(&gf_api, std::memory_order_release);

    test_take_off();

    std::printf("take_off: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
