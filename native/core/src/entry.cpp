// SPDX-License-Identifier: MIT
// kiln.internal.entry (entry_internal.h).
#include "entry.h"

#include "guard.h"
#include "log.h"
#include "registry.h"

namespace kiln::entry {
namespace {
Calls g_calls;
KilnResult KILN_CALL before(KilnOwner owner, KilnTaskFn fn, void* user) { return g_calls.before(owner, fn, user); }
const KilnEntryInternalApi g_table = {{sizeof(KilnEntryInternalApi), KILN_ENTRY_INTERNAL_VERSION}, &before};
}  // namespace

const KilnEntryInternalApi* internal_table() { return &g_table; }

void run(bool mods) {
    if (!mods) return g_calls.skip();
    g_calls.run([](KilnOwner owner) { return reg::owner_alive(owner); },
                [](KilnTaskFn fn, void* user) {
                    unsigned long code = 0;
                    return guard::task(fn, user, &code);
                },
                [](KilnOwner owner) { KLOG_E("boot: %s failed in its last step before the game's start; the start goes on", reg::owner_name(owner).c_str()); });
}

}  // namespace kiln::entry
