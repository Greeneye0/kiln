#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Exercise the production colour guard functions with deterministic fake disk I/O, without Windows or a game."""
import os
from pathlib import Path
import subprocess
import tempfile

here = Path(__file__).resolve().parent
source = (here.parent / 'chat_colors.cpp').read_text()


def function(signature):
    start = source.index(signature)
    brace = source.index('{', start)
    depth = 1
    end = brace + 1
    while depth:
        depth += (source[end] == '{') - (source[end] == '}')
        end += 1
    return source[start:end]


functions = '\n'.join(function(s) for s in (
    'bool guard_before()', 'void chat_colors_after_frame()', 'void chat_colors_exit()'))
harness = r'''
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <future>
#include <mutex>
#include "chat_rich_cache.h"
using namespace std::chrono_literals;
namespace cr = kui::chat_rich;
std::mutex g_guard_mu;
cr::Guard g_guard;
std::atomic<bool> g_guard_active{false};
std::atomic<bool> g_markup_live{true}, g_names_live{true}, disk{false};
std::promise<void> entered, resume;
std::shared_future<void> resumed;
bool block_write = true, block_delete = false, fail_write = false;
void markup_off(const char*) { g_markup_live = false; }
void names_off(const char*) { g_names_live = false; }
bool write_marker() {
    if (block_write) { entered.set_value(); resumed.wait(); }
    if (fail_write) return false;
    disk = true;
    return true;
}
void delete_marker() {
    if (block_delete) { entered.set_value(); resumed.wait(); }
    disk = false;
}
#define CHECK(x) do { if (!(x)) { std::fprintf(stderr, "guard CHECK failed: %s\n", #x); std::abort(); } } while (0)
'''
main = r'''
void reset() {
    g_guard = {};
    g_guard_active.store(false, std::memory_order_relaxed);
    g_markup_live = g_names_live = true;
    disk = false;
    entered = std::promise<void>();
    resume = std::promise<void>();
    resumed = resume.get_future().share();
}
int main() {
    reset();
    auto writing = std::async(std::launch::async, [] { return guard_before(); });
    entered.get_future().wait();
    std::promise<void> second_started;
    auto second = std::async(std::launch::async, [&] {
        second_started.set_value();
        const bool allowed = guard_before();
        CHECK(!allowed || disk.load());  // no substitution may pass the writer before its marker exists
        return allowed;
    });
    second_started.get_future().wait();
    second.wait_for(100ms);
    resume.set_value();
    CHECK(writing.get() && second.get() && disk);

    // A failed first writer must also refuse callbacks already waiting behind it.
    reset();
    block_write = false;
    fail_write = true;
    CHECK(!guard_before());
    CHECK(!guard_before() && !disk);
    fail_write = false;

    // An idle frame's deletion must finish before a new hook writes its trial marker.
    reset();
    block_delete = true;
    g_guard.on_disk = true;
    g_guard.idle = cr::kIdleFrames - 1;
    g_guard_active.store(true, std::memory_order_release);
    disk = true;
    auto clearing = std::async(std::launch::async, [] { chat_colors_after_frame(); });
    entered.get_future().wait();
    auto restarting = std::async(std::launch::async, [] { return guard_before(); });
    restarting.wait_for(100ms);
    resume.set_value();
    clearing.get();
    CHECK(restarting.get() && disk);
    block_delete = false;
    chat_colors_exit();
    CHECK(!disk);
    std::puts("chat_colors_guard: 6 checks passed");
}
'''
base = Path(os.environ.get('KILN_OUT', tempfile.gettempdir()))
base.mkdir(parents=True, exist_ok=True)
with tempfile.TemporaryDirectory(prefix='chat-colors-guard-', dir=base) as tmp:
    cpp = Path(tmp) / 'guard.cpp'
    exe = Path(tmp) / 'guard'
    cpp.write_text(harness + functions + main)
    subprocess.run(['g++', '-std=c++20', '-O1', '-g', '-Wall', '-Wextra', '-Werror', '-pthread',
                    '-fsanitize=address,undefined', '-fno-sanitize-recover=all', '-I', str(here.parent),
                    str(cpp), '-o', str(exe)], check=True)
    subprocess.run([str(exe)], check=True, timeout=10)
