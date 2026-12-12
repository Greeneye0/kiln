// SPDX-License-Identifier: MIT
// UI owns the keyboard during chat editing, the Kiln menu and the wheel. Do not
// sample a blocked key, including the "pressed since last query" bit.
#pragma once
#include <cstddef>

namespace kemf {
template<class Ui>
bool mod_keys_blocked(const Ui* ui) {
    return ui && ui->header.size >= offsetof(Ui, mod_keys_blocked) + sizeof(ui->mod_keys_blocked) &&
           ui->mod_keys_blocked && ui->mod_keys_blocked();
}

template<class Ui, class Query>
short mod_key_state(const Ui* ui, int key, Query query) {
    return mod_keys_blocked(ui) ? 0 : query(key);
}
} // namespace kemf
