// SPDX-License-Identifier: MIT
// kiln#328: exercise the real client gate, ClassHints detour and WinSpace under Wine, without the game.
#include "../look.cpp"

#include <string_view>
#include <thread>

namespace {
namespace look = kiln::skills::look;
int failures = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    if (!ok) ++failures;
}

struct Bundle {
    uint64_t hints = 0;  // no game rows
    look::UiColor keys[4];
    float ring = 10;
} bundle[2];
Bundle* current = bundle;
Bundle** context = &current;
float canvas = 1;
uint32_t side = KILN_SIDE_CLIENT;
bool qualified = true, install = true;
void (*draw)(void*) = nullptr;
using Reader = void (*)();
void original(void* arg) { (*static_cast<Reader*>(arg))(); }
void frame(Reader read) { draw(&read); }

KilnHooksApi hooks = [] {
    KilnHooksApi h{};
    h.header.size = sizeof h;
    h.header.version = 2;
    h.raw_detour = [](KilnOwner, uintptr_t, const KilnHookOrder*, void* fn, void** next, KilnHandle* out) -> KilnResult {
        if (!install) return KILN_ERR_UNAVAILABLE;
        draw = reinterpret_cast<void (*)(void*)>(fn);
        *next = reinterpret_cast<void*>(&original);
        *out = 1;
        return KILN_OK;
    };
    h.revoke = [](KilnHandle) -> KilnResult { return KILN_OK; };
    return h;
}();

KilnApi api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.side = [] { return side; };
    a.log = [](KilnOwner, int32_t, KilnStr) {};
    a.service = [](KilnStr n, uint32_t) -> const void* {
        return std::string_view(n.ptr, n.len) == KILN_HOOKS_SERVICE ? &hooks : nullptr;
    };
    a.feature = [](KilnStr n) {
        const std::string_view name(n.ptr, n.len);
        return name == "skills.labels" || (name == "qualified/skills.labels" && qualified);
    };
    a.symbol = [](KilnStr n, uintptr_t* out) -> KilnResult {
        *out = std::string_view(n.ptr, n.len) == "preview/UiContext" ? reinterpret_cast<uintptr_t>(&context)
                                                                   : reinterpret_cast<uintptr_t>(&canvas);
        return KILN_OK;
    };
    a.constant = [](KilnStr n, int64_t* out) -> KilnResult {
        const std::pair<std::string_view, int64_t> fields[] = {
            {"preview/ui.bundle", 0}, {"skills/ui.class_hints", 0}, {"skills/ui.class_hints_count", 4},
            {"skills/ui.ring_radius", offsetof(Bundle, ring)}, {"skills/ui.color_size", 8},
            {"skills/ui.key_warrior", 8}, {"skills/ui.key_mage", 16}, {"skills/ui.key_ranger", 24},
            {"skills/ui.key_neutral", 32}, {"skills/hint.size", 36}, {"skills/hint.label", 0},
            {"skills/hint.primary", 16}, {"skills/hint.color", 20}, {"skills/hint.direction", 28},
            {"skills/hint.distance", 32}};
        for (const auto& [key, value] : fields)
            if (key == std::string_view(n.ptr, n.len)) return *out = value, KILN_OK;
        return KILN_ERR_UNAVAILABLE;
    };
    return a;
}();

bool state(uintptr_t p, DWORD expected) {
    MEMORY_BASIC_INFORMATION mbi{};
    return VirtualQuery(reinterpret_cast<void*>(p), &mbi, sizeof mbi) && mbi.State == expected;
}

uintptr_t rows() {
    return reinterpret_cast<uintptr_t>(&current->hints) + static_cast<int32_t>(current->hints);
}
void read_label() {
    check(current->hints >> 32 == 1 && state(rows(), MEM_COMMIT) && *reinterpret_cast<uint8_t*>(rows()) == 42,
          "ClassHints sees one committed mod row");
}
}  // namespace

int main() {
    auto& mem = look::label_memory();
    side = KILN_SIDE_SERVER;
    look::init(&api, 1);
    check(!mem.booted() && !draw, "server skips label reservation");
    side = KILN_SIDE_CLIENT;
    qualified = false;
    look::init(&api, 1);
    check(!mem.booted() && !draw, "unqualified client skips label reservation");
    qualified = true;
    install = false;
    look::init(&api, 1);
    check(!mem.booted() && !draw, "failed hook skips label reservation");
    install = true;
    look::init(&api, 1);
    look::ready(false);
    check(mem.booted() && draw && look::labels_on() && !mem.raw().arenas().empty(), "qualified client boots labels");
    if (failures) return 1;
    for (const auto& a : mem.raw().arenas()) check(state(a.base, MEM_RESERVE) && !a.used, "boot reserves only");
    frame([] { check(!current->hints, "no definitions leaves the header untouched"); });
    check(mem.raw().chunks().empty(), "no labels commits no pages");

    look::LabelDef label;
    label.guid[0] = 42;
    look::set_labels({label});
    frame(read_label);
    const uintptr_t buf = look::g_ls.buf;
    check(!current->hints && buf, "game header restored after first draw");
    frame(read_label);
    check(!current->hints && look::g_ls.buf == buf, "unchanged frame reuses the copy");
    frame([] { current->hints &= UINT32_MAX; });
    check(!current->hints, "a changed count cannot leave the temporary row pointer in the bundle");
    frame([] { current->hints += 36; });
    check(!current->hints, "a slice into the temporary row buffer is also restored");
    frame([] { current->hints = 8; });
    check(current->hints == 8, "a replacement header pointing elsewhere is left alone");
    current->hints = 0;
    ++current;
    frame(read_label);
    check(!bundle[0].hints && !bundle[1].hints, "switching bundles leaves neither redirected");
    look::set_labels({});
    frame([] { check(!current->hints, "owner removal draws game rows"); });
    look::set_labels({label});
    const auto arenas = mem.raw().arenas();
    frame([] {
        frame(read_label);
        std::thread exiting(look::shutdown_labels);
        exiting.join();
        check(!look::labels_on() && look::label_memory().booted(), "shutdown defers release during the outer draw");
        read_label();
    });
    check(!current->hints && !mem.booted() && !look::g_ls.buf && !look::g_prepared[0],
          "last reader restores the header and clears cached pointers");
    for (const auto& a : arenas) check(state(a.base, MEM_FREE), "shutdown released the reservation");
    look::shutdown_labels();
    look::init(&api, 2);
    look::ready(false);
    frame([] { check(!current->hints, "re-init has no stale labels"); });
    check(mem.booted() && mem.raw().chunks().empty(), "re-init starts without committed chunks");
    look::shutdown_labels();
    std::printf("%s skills-look-native-test\n", failures ? "FAIL" : "PASS");
    return failures ? 1 : 0;
}
