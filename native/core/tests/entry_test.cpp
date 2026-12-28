// SPDX-License-Identifier: MIT
// kiln.internal.entry's list (src/entry.h): one call right before the game's own code, in order, once, for owners that are
// still there; a fault stops nothing; a start without mods calls nobody; nobody asked: nothing happens.
#include <cstdio>
#include <cstdlib>
#include <string>

#include "entry.h"

#define CHECK(c) do { if (!(c)) { std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); std::exit(1); } } while (0)

namespace {
std::string said;
kiln::entry::Calls* now;
KilnResult from_inside;
void KILN_CALL a(void* u) { said += 'a', said += *static_cast<const char*>(u); }
void KILN_CALL b(void*) { said += 'b'; }
void KILN_CALL asks_again(void*) { from_inside = now->before(1, &b, nullptr); }

unsigned faults;
KilnOwner faulted_owner;
void run(kiln::entry::Calls& calls, KilnOwner gone = 0, KilnTaskFn faults_in = nullptr) {
    calls.run([&](KilnOwner o) { return o != gone; },
              [&](KilnTaskFn fn, void* user) { return fn != faults_in && (fn(user), true); },
              [&](KilnOwner o) { ++faults, faulted_owner = o; });
}
}  // namespace

int main() {
    char x = 'x', y = 'y';
    {
        kiln::entry::Calls calls;
        run(calls);
        CHECK(said.empty() && calls.before(1, &a, &x) == KILN_ERR_UNAVAILABLE);
    }
    {
        kiln::entry::Calls calls;
        now = &calls;
        CHECK(calls.before(0, &a, &x) == KILN_ERR_INVALID_ARGUMENT && calls.before(1, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(calls.before(1, &a, &x) == KILN_OK && calls.before(2, &b, nullptr) == KILN_OK && calls.before(3, &asks_again, nullptr) == KILN_OK &&
              calls.before(1, &a, &y) == KILN_OK);
        run(calls);
        CHECK(said == "axbay" && from_inside == KILN_ERR_UNAVAILABLE && !faults);
        run(calls);
        CHECK(said == "axbay");  // once in a process
    }
    {
        said.clear();
        kiln::entry::Calls calls;
        CHECK(calls.before(1, &b, nullptr) == KILN_OK && calls.before(2, &a, &x) == KILN_OK && calls.before(4, &a, &y) == KILN_OK);
        run(calls, 2, &b);
        CHECK(said == "ay" && faults == 1 && faulted_owner == 1);
    }
    {
        said.clear();
        kiln::entry::Calls calls;
        CHECK(calls.before(1, &b, nullptr) == KILN_OK);
        calls.skip();
        run(calls);
        CHECK(said.empty() && calls.before(1, &b, nullptr) == KILN_ERR_UNAVAILABLE);
    }
    std::puts("entry: PASS");
}
