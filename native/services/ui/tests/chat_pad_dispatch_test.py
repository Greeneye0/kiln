#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Run the real pad_key and keys_dispatch_to bodies with owner/listener stand-ins (no Windows or game).

Like per_caller_test.py, extract only the platform-independent dispatch bodies. In particular own_route handles an
existing claim, not a new owner's offer: chat must run after own_offer but before the ordinary key subscribers.
"""
import os
from pathlib import Path
import subprocess

here = Path(__file__).resolve().parent
out = Path(os.environ['KILN_OUT']) / 'ui-chat-pad-test'
out.mkdir(parents=True, exist_ok=True)
input_cpp = (here.parent / 'input.cpp').read_text()
keys_cpp = (here.parent / 'keys.cpp').read_text()
header = (here.parent / 'ui.h').read_text()


def function(source, signature):
    start = source.index(signature)
    return source[start:source.index('\n}', start) + 2]


code = r'''
#include <algorithm>
#include <atomic>
#include <cassert>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <memory>
#include <mutex>
#include <vector>
#include "chat_keys.h"
using ChatPadFn = bool (*)(uint32_t, uint32_t, bool);
#include "services/kiln_ui.h"
#include "services/kiln_ui_input.h"
static_assert(sizeof(KilnUiKey) == 20 && sizeof(KilnUiPadKey) == 28);
static_assert(offsetof(KilnUiPadKey, key) == 0);
struct OwnInput { uint32_t vk{}, scan{}, mods{}, controller{}, time{}; bool text_input{}, captured{}; };
struct CallbackLifetime {
    std::recursive_mutex gate;
    std::atomic<bool> active{true};
    struct Invocation { explicit Invocation(CallbackLifetime*) {} };
};
struct KeySub : CallbackLifetime { uint32_t flags = KILN_UI_KEYS_PAD; uint64_t owner = 0; int fn = 0; void* user = nullptr; };
void note_pad_keep(uint8_t, uint64_t, uint32_t) {}
std::mutex g_mu;
std::vector<std::shared_ptr<KeySub>> g_subs{std::make_shared<KeySub>()};
thread_local CallbackLifetime* t_callback = nullptr;
bool t_synthetic = false;
std::atomic<bool> g_text_input{false};
std::atomic<ChatPadFn> g_chat_pad{nullptr};
kui::chat_keys::Router router;
std::vector<int> seen;
bool owner_wants = false, owner_takes = false, claimed = false;
uint32_t claim_controller = 0, claim_vk = 0;
bool own_wanted(uint32_t) { return owner_wants || claimed; }
bool own_route(const OwnInput& e, bool down, bool, bool* keep) {
    if (!claimed || e.controller != claim_controller || e.vk != claim_vk) return false;
    seen.push_back(4);  // the existing claim's transition
    if (!down) claimed = false;
    *keep = down;
    return true;
}
bool own_offer(const OwnInput& e) {
    seen.push_back(1);
    if (owner_takes) { claimed = true; claim_controller = e.controller; claim_vk = e.vk; }
    return owner_takes;
}
int GetMessageTime() { return 0; }
void set_error(const char*) { assert(false); }
void count_mouse_locked() {}
KilnUiPadKey last{};
bool guarded_key(int, const KilnUiKey* key, void*, bool* consumed) {
    // Old listeners still receive scan zero. A size-aware listener can also read the tail.
    assert(key->scan == 0 && key->size >= sizeof(KilnUiPadKey));
    last = *reinterpret_cast<const KilnUiPadKey*>(key);
    seen.push_back(3); *consumed = false; return true;
}
bool chat(uint32_t vk, uint32_t mods, bool down) {
    seen.push_back(2);
    return router.pad(vk, mods, down);
}
'''
start = header.index('bool keys_dispatch_to(')
code += header[start:header.index(';', start) + 1] + '\n'
code += function(keys_cpp, 'bool keys_dispatch_to(') + '\n'
start = header.index('bool pad_key(')
code += header[start:header.index(';', start) + 1] + '\n'
code += function(input_cpp, 'bool pad_key(') + '\n'
code += r'''
int main() {
    using kui::chat_keys::Action;
    constexpr uint32_t up = kui::pad::kVkFirst;
    g_chat_pad.store(&chat);
    router.focus(true);
    Action action{};
    // A new owning subscriber must get its offer before chat. The release is its own too.
    owner_wants = owner_takes = true;
    assert(pad_key(1, up, true, 0, false));
    assert((seen == std::vector<int>{1}));
    assert(!router.take(action));
    seen.clear();
    assert(!pad_key(1, up, false, 0, false));
    assert((seen == std::vector<int>{4}) && !claimed);
    // A passing owner is offered once, then chat takes the press before ordinary subscribers.
    owner_takes = false;
    seen.clear();
    assert(pad_key(1, up, true, 0, false));
    assert((seen == std::vector<int>{1, 2}));
    assert(router.take(action) && action == Action::Older);
    seen.clear();
    assert(!pad_key(1, up, false, 0, false));
    assert(!seen.empty() && seen.back() == 3);  // chat never swallows a release
    // Kiln's menus have input: chat gets nothing, ordinary subscribers still see the press.
    seen.clear();
    assert(!pad_key(1, up, true, 0, true));
    assert((seen == std::vector<int>{1, 3}));
    assert(!router.take(action));
    // No typing focus, or a trigger held: chat passes the press to the ordinary subscribers.
    router.focus(false);
    seen.clear();
    assert(!pad_key(1, up, true, 0, false));
    assert((seen == std::vector<int>{1, 2, 3}));
    router.focus(true);
    seen.clear();
    assert(!pad_key(1, up, true, kui::pad::kModLT, false));
    assert((seen == std::vector<int>{1, 2, 3}));
    // The sink being absent (ui.chatPad off) leaves both kinds of subscriber unchanged.
    g_chat_pad.store(nullptr);
    seen.clear();
    assert(!pad_key(1, up, true, 0, false));
    assert((seen == std::vector<int>{1, 3}));
    g_chat_pad.store(&chat);
    seen.clear();
    assert(!pad_key(2, up, true, kui::pad::kModRS, false));
    assert((seen == std::vector<int>{1, 2, 3}));
    assert(last.key.mods == KILN_UI_MOD_PAD_RS && last.controller == 2 && !last.disconnected);
    assert(!pad_key(2, up, false, 0, false, true));
    assert(!last.key.down && last.controller == 2 && last.disconnected);
    std::puts("chat_pad_dispatch: 8 scenarios passed");
}
'''
cpp = out / 'chat_pad_dispatch_test.cpp'
cpp.write_text(code)
exe = out / 'chat_pad_dispatch_test'
subprocess.run(['g++', '-std=c++20', '-O1', '-g', '-Wall', '-Wextra', '-Werror', '-pthread',
                '-I' + str(here.parent), '-I' + str(here.parents[2] / 'core/abi'), '-fsanitize=address,undefined', '-fno-sanitize-recover=all',
                str(cpp), '-o', str(exe)], check=True)
subprocess.run([str(exe)], check=True)
