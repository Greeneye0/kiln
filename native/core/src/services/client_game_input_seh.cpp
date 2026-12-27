// SPDX-License-Identifier: MIT
// gate: binder localPlayer (the game client's world session, local player, input writer and game input kiln.client
// reads and emits through the local player's own input path: the client-owned kind localPlayer,
// schema/registry/localPlayer.json; DESIGN 8.1 G15)
// SEH-guarded calls for kiln.client.game_input (client_game_input_service.cpp). Kept in their own translation unit, as
// kiln.hooks' are (hooks_seh.cpp): a function using __try/__except holds no C++ object with a destructor. A fault in a
// subscriber, a repeat condition or a play's done callback returns false instead of taking the game down.
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <malloc.h>  // _resetstkoflw

#include "services/kiln_client_game_input.h"

namespace kiln::game_input_seh {

static void reset_stack(unsigned long code) {
    if (code == EXCEPTION_STACK_OVERFLOW) _resetstkoflw();
}

bool call(KilnGameInputFn fn, KilnGameInputSample* sample, void* user, unsigned long* code) {
    __try {
        fn(sample, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        reset_stack(*code);
        return false;
    }
}

bool call_cond(KilnGameInputCondFn fn, const KilnGameInputSample* sample, void* user, bool* out, unsigned long* code) {
    __try {
        *out = fn(sample, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        reset_stack(*code);
        return false;
    }
}

bool decided(KilnGameInputTapHoldFn fn, uint32_t decision, const KilnGameInputSample* sample, void* user,
             unsigned long* code) {
    __try {
        fn(decision, sample, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// v3: a play's done callback (a fault ends that play without further calls).
bool done(KilnGameInputDoneFn fn, const KilnGameInputResult* result, void* user, unsigned long* code) {
    __try {
        fn(result, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        reset_stack(*code);
        return false;
    }
}

}  // namespace kiln::game_input_seh
