// SPDX-License-Identifier: MIT
// gate: binder frame worldState (kiln.queries: per-frame reads of live state, the Gate's frame views; the game's water writes, since 0.2.0-dev.32.17)
#ifndef KILN_QUERIES_SEH_H
#define KILN_QUERIES_SEH_H
#include <cstddef>
#include <cstdint>

namespace kq {
// Structured-exception guard around raw reads and writes of game memory. False: it faulted.
bool seh_copy(uintptr_t address, void* out, size_t n);
bool seh_write(uintptr_t address, const void* in, size_t n);
}  // namespace kq
#endif
