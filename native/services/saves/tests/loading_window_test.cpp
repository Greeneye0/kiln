// SPDX-License-Identifier: MIT
// The load's window (loading_window.h): taken once, by the event that opened it, closed whatever happens.
#include "../loading_window.h"

#include <cassert>
#include <thread>

using ksaves::LoadingWindow;
using Ms = std::chrono::milliseconds;

int main() {
    LoadingWindow w;
    assert(!w.begin(1));  // nothing open
    w.open(5);
    assert(!w.begin(4) && w.begin(5) && !w.begin(5));
    w.done(4);  // not this load's
    w.done(5);
    assert(w.close(Ms(0)) == LoadingWindow::End::Done);
    assert(!w.begin(5));

    w.open(6);
    assert(w.close(Ms(0)) == LoadingWindow::End::Unanswered);
    assert(!w.begin(6));
    w.done(6);  // after the close: nothing

    w.open(7);
    assert(w.begin(7));
    assert(w.close(Ms(30)) == LoadingWindow::End::Unfinished);

    // done wakes a waiting load step.
    w.open(8);
    const auto t0 = std::chrono::steady_clock::now();
    std::thread t([&] {
        std::this_thread::sleep_for(Ms(50));
        assert(w.begin(8));
        w.done(8);
    });
    assert(w.close(Ms(5000)) == LoadingWindow::End::Done);
    assert(std::chrono::steady_clock::now() - t0 < Ms(3000));
    t.join();
    assert(ksaves::kLoadingWait == Ms(2000));
}
