// SPDX-License-Identifier: MIT
#include "library_catalog_fixture.h"
using namespace library_catalog_fixture;

extern "C" {
Host* catalog_make() { return new Host; }
const Table* catalog_table(Host* h) { return &h->bridge.table; }
void catalog_drop(Host* h) { delete h; }
void catalog_enabled(Host* h, int active) { h->enabled = active != 0; }
void catalog_accept(Host* h, int active) { h->accept = active != 0; }
void catalog_deliver(Host* h, int64_t value) { h->dispatch(value); }
uint32_t catalog_installs(Host* h) { return h->installs; }
uint32_t catalog_originals(Host* h) { return h->originals; }
uint32_t catalog_faults(Host* h) { return h->faults; }
}
