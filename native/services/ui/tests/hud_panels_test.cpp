// SPDX-License-Identifier: MIT
// Public C calls through the real host handshake, without a renderer or a CLR.
#include <cassert>
#include <cstdio>
#include <thread>
#include "services/kiln_hooks.h"
#include "services/kiln_ui_hudpanels.h"

#include "../ui.h"
#include "../hud_panels.h"
namespace {
KilnUiFrame f{};
KilnHooksApi hooks{};
KilnOwnerRetiringFn observer = nullptr;
KilnOwner last_cleaned = 0;
int retired = 0;
KilnResult KILN_CALL fake_add(KilnOwner o, KilnStr id, const KilnHudPanelOptions* opt, KilnHandle* out) {
    assert(o == 7 && id.len == 1 && opt->height == 44);
    *out = 73;
    return KILN_OK;
}
KilnResult KILN_CALL fake_visible(KilnOwner o, KilnHandle h, uint32_t shown) {
    return o == 7 && h == 73 && !shown ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL read_layout(KilnOwner o, KilnHandle h, const KilnUiFrame* frame, KilnHudPanelLayout* out) {
    if (h != 73 || o != 7) return KILN_ERR_NOT_FOUND;
    assert(frame == &f);
    out->frame = frame->frame;
    out->width = frame->width;
    return KILN_OK;
}
KilnResult KILN_CALL fake_release(KilnOwner, KilnHandle h) { return h == 73 ? KILN_OK : KILN_ERR_NOT_FOUND; }
void check_thread(KilnHandle handle) {
    KilnHudPanelLayout other{};
    other.size = sizeof other;
    assert(kui::panels::api.read(7, handle, &other) == KILN_ERR_WRONG_THREAD);
}
void KILN_CALL retire(KilnOwner o) {
    assert(kui::owner_gone(o) && last_cleaned == o);  // native callbacks disabled before crossing into managed code
    if (o == 7) ++retired;
}
}
namespace kui {
std::atomic<bool> g_overlay_failed{false};
thread_local CallbackLifetime* t_callback = nullptr;
void logf(int, const char*, ...) {}
void frame_owner_retired(KilnOwner) {}
void keys_owner_retired(KilnOwner) {}
void input_owner_retired(KilnOwner) {}
void own_owner_retired(KilnOwner) {}
void share_owner_retired(KilnOwner) {}
void rumble_owner_retired(KilnOwner) {}
void game_triggers_owner_retired(KilnOwner) {}
void game_owner_retired(KilnOwner) {}
void render_owner_retired(KilnOwner) {}
void wheel_owner_retired(KilnOwner) {}
void native_pass_owner_retired(KilnOwner) {}
void sessions_owner_retired(KilnOwner) {}
KilnResult KILN_CALL outline_clear(KilnOwner owner) { last_cleaned = owner; return KILN_OK; }
}
int main() {
    using namespace kui::panels;
    KilnApi core{};
    core.service = [](KilnStr name, uint32_t version) -> const void* {
        assert(std::string_view(name.ptr, name.len) == KILN_HOOKS_SERVICE && version == 2);
        return &hooks;
    };
    hooks.subscribe_owner_retiring = [](KilnOwner, KilnOwnerRetiringFn fn, void*, KilnHandle* out) -> KilnResult {
        observer = fn;
        *out = 41;
        return KILN_OK;
    };
    hooks.header = {offsetof(KilnHooksApi, subscribe_owner_retiring), 2};
    assert(!kui::owner_retire_attach(&core, 45) && !observer);
    hooks.header = {sizeof hooks, 1};
    assert(!kui::owner_retire_attach(&core, 45) && !observer);
    hooks.header.version = 2;
    assert(kui::owner_retire_attach(&core, 45) && observer);
    observer(99, nullptr);  // revoked before provider startup
    KilnHudPanelOptions options{};
    options.size = sizeof options;
    options.height = 44;
    KilnHandle handle = 9;
    const KilnStr id{"x", 1};
    assert(api.header.size == sizeof api && api.header.version == 1);
    assert(api.register_panel(7, id, &options, &handle) == KILN_ERR_UNAVAILABLE && !handle);
    Provider callbacks{{sizeof(Provider), 1}, fake_add, fake_visible, read_layout, fake_release, retire};
    auto bad = callbacks;
    bad.retire = nullptr;
    assert(host.attach(&bad) != KILN_OK);
    bad = callbacks;
    bad.header.size -= 1;
    assert(host.attach(&bad) != KILN_OK);
    assert(host.attach(&callbacks) == KILN_OK);
    assert(host.attach(&callbacks) == KILN_ERR_UNAVAILABLE);
    callbacks.read = nullptr;  // the bridge copied the provider
    assert(host.attach(&callbacks) != KILN_OK);
    assert(api.register_panel(0, id, &options, &handle) == KILN_ERR_INVALID_ARGUMENT);
    assert(api.register_panel(99, id, &options, &handle) == KILN_ERR_REVOKED);
    --options.size;
    assert(api.register_panel(7, id, &options, &handle) == KILN_ERR_INVALID_ARGUMENT);
    ++options.size;
    assert(api.register_panel(7, id, &options, &handle) == KILN_OK && handle == 73);
    assert(api.set_visible(7, handle, 2) == KILN_ERR_INVALID_ARGUMENT);
    assert(api.set_visible(7, handle, 0) == KILN_OK);
    KilnHudPanelLayout layout{};
    layout.size = sizeof layout;
    assert(api.read(7, handle, &layout) == KILN_ERR_WRONG_THREAD);
    kui::CallbackLifetime callback;
    kui::t_callback = &callback;
    callback.frame_owner = 7;
    assert(api.read(7, handle, &layout) == KILN_ERR_WRONG_THREAD);  // no active frame
    kui::t_in_frame = &f;
    callback.frame_owner = 1;
    assert(api.read(7, handle, &layout) == KILN_ERR_WRONG_THREAD);  // another owner's frame callback
    callback.frame_owner = 7;
    std::thread worker(check_thread, handle);
    worker.join();
    --layout.size;
    assert(api.read(7, handle, &layout) == KILN_ERR_INVALID_ARGUMENT);
    ++layout.size;
    f.frame = 21;
    f.width = 1920;
    assert(api.read(7, handle, &layout) == KILN_OK && layout.frame == 21 && layout.width == 1920);
    ++f.frame;
    f.width = 2560;
    assert(api.read(7, handle, &layout) == KILN_OK && layout.frame == 22 && layout.width == 2560);
    assert(api.read(7, handle + 1, &layout) == KILN_ERR_NOT_FOUND && layout.frame == 0);
    assert(api.release(99, handle) == KILN_ERR_REVOKED);
    // The overlay may permanently stop after publication. Retirement and explicit release must still work.
    kui::g_overlay_failed = true;
    KilnHandle unavailable = 9;
    assert(api.register_panel(7, id, &options, &unavailable) == KILN_ERR_UNAVAILABLE && !unavailable);
    assert(api.read(7, handle, &layout) == KILN_ERR_UNAVAILABLE && layout.frame == 0);
    assert(api.set_visible(7, handle, 0) == KILN_ERR_UNAVAILABLE);
    assert(api.release(7, handle) == KILN_OK);
    observer(7, nullptr);
    observer(7, nullptr);
    assert(api.release(7, handle) == KILN_ERR_REVOKED);
    kui::t_callback = nullptr;
    kui::t_in_frame = nullptr;
    assert(retired == 1);
    std::puts("HUD panels: host attachment, ABI sizes, owner scope, current frames and release passed");
}
