// SPDX-License-Identifier: MIT
#include "../src/state_writer.h"
#include <cassert>
#include <cstdio>
#include <future>
#include <vector>

namespace {
std::promise<void> flushing, release;
const auto tick = std::this_thread::get_id();
std::vector<std::string> seen;
void write(const std::filesystem::path& file, const std::string& text) {
    assert(std::this_thread::get_id() != tick);
    seen.push_back(file.string() + "/" + text);
    if (text == "first") {
        flushing.set_value();
        release.get_future().wait();
        throw 1;  // the following snapshot must still land
    }
}
}

int main() {
    kiln::StateWriter writer(write);
    assert(writer.submit("bounds", "first"));
    flushing.get_future().wait();
    // While the disk is stalled the tick can still set, reset, drop and submit a different file.
    assert(writer.submit("bounds", "set"));
    assert(writer.submit("bounds", "reset"));
    assert(writer.submit("other", "changed"));
    assert(writer.submit("bounds", "dropped"));
    release.set_value();
    writer.stop();
    assert((seen == std::vector<std::string>{"bounds/first", "bounds/dropped", "other/changed"}));
    assert(!writer.submit("bounds", "late"));
    std::puts("state writer: off tick, latest per file, continued after a fault, drained at exit");
}
