// SPDX-License-Identifier: MIT
// The indirect jump and its pointer can change independently between staging and publication.
#include <greeneye/jumppatch.h>
#include <cassert>
#include <cstdio>
#include <memory>
#include <vector>
struct Slot {
    uint8_t* target;
    uint8_t saved[32] = {}, beforeWrite[32] = {};
    bool staged = false, chained = false, call = false;
    uint8_t* writeAt = nullptr;
    size_t writeLength = 0;
    void* base = nullptr;
};
std::vector<std::unique_ptr<Slot>> g_slots;
int g_slotsLock;
void AcquireSRWLockExclusive(int*) {}
void ReleaseSRWLockExclusive(int*) {}
const void* unreadable = nullptr;
bool Copy(void* out, const void* in, size_t n) {
    if (in == unreadable) return false;
    memcpy(out, in, n);
    return true;
}
void* Refuse(Slot*) { return nullptr; }
#include "jump_snapshot.inc"

int main() {
    alignas(8) uint8_t site[32] = {0xFF, 0x25, 10};  // jmp [rip+10], pointer in site[16..24)
    auto s = std::make_unique<Slot>();
    s->target = site;
    memcpy(s->saved, site, 12);
    s->writeAt = site + 16;
    s->writeLength = sizeof(void*);
    void* first = site + 24;
    void* other = site + 25;
    memcpy(site + 16, &first, sizeof first);
    s->chained = true;
    unreadable = site + 16;
    assert(LedTo(*s) == nullptr);
    unreadable = nullptr;
    assert(LedTo(*s) == first);
    s->chained = false;
    s->base = first;
    memcpy(site + 16, &other, sizeof other);
    assert(Place(std::move(s)) == nullptr && g_slots.empty());
    std::puts("Greeneye: guarded cell read, changed pointer declined before staging");
}
