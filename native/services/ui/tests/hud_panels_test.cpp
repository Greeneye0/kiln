// SPDX-License-Identifier: MIT
// Public C calls through the real host handshake, without a renderer or a CLR.
#include <cassert>
#include <cstdio>
#include "services/kiln_ui_hudpanels.h"

#include "../hud_panels.h"
namespace {
KilnUiFrame f{};
KilnOwner drawing = 0;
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
void KILN_CALL retire(KilnOwner o) { if (o == 7) ++retired; }
}
namespace kui {
bool owner_gone(KilnOwner o) { return o == 99; }
const KilnUiFrame* hud_frame_for(KilnOwner o) { return o == drawing ? &f : nullptr; }
}
int main() {
    using namespace kui::panels;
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
    drawing = 1;
    assert(api.read(7, handle, &layout) == KILN_ERR_WRONG_THREAD);
    drawing = 7;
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
    assert(api.release(7, handle) == KILN_OK);
    owner_retired(7);
    assert(retired == 1);
    std::puts("HUD panels: host attachment, ABI sizes, owner scope, current frames and release passed");
}
