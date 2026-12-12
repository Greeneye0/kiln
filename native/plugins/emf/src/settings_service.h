// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-emf: a private service table; it writes no game memory)
// kiln.emf.settings v1: kiln-emf's own mod settings for Kiln's menu (managed Kiln.Ui, services/Kiln.Ui/EmfSettingsService.cs
// holds the matching `internal struct Table`). Private to the two sides, like kiln.set.ui (plugins/set/src/overlay.h): it is
// not in core/abi/services (no generated bindings) and not in include/emf (that is the public EMF mod SDK). Kiln.Ui finds it
// with Services.Get<Table>("kiln.emf.settings", 1) and checks header.size and header.version, as SetTools does; kiln-emf
// registers it in kiln_plugin_main. A core or a kiln-emf without it: the menu falls back to emf/commands.txt.
//
// Every function may be called from any thread. The store behind them is the one setting_declare / setting_set / the `set`
// command use (settings.cpp, one mutex), so a change from here takes the same rules and reaches the mods' on_setting_changed
// watchers at the next world step, and the ini is written by kiln-emf's disk thread (io_post), not by the caller.
#pragma once
#include <stdint.h>

#include "kiln_api.h"

#define KILN_EMF_SETTINGS_SERVICE "kiln.emf.settings"
#define KILN_EMF_SETTINGS_VERSION 1u

/* Results of set. KILN_OK (0) and the standard codes: KILN_ERR_INVALID_ARGUMENT (an empty or overlong mod or key, a null
 * string with a length), KILN_ERR_NOT_FOUND (no such loaded mod), KILN_ERR_UNAVAILABLE (locked, see `set`). The codes from 200 are
 * kiln-emf's own checks of the value, in the order its rules apply them (settings.cpp normalize). */
#define KILN_EMF_SETTINGS_ERR_NOT_NUMBER 200   /* a number setting got text that is no number */
#define KILN_EMF_SETTINGS_ERR_NOT_WHOLE 201    /* an int setting got a fraction */
#define KILN_EMF_SETTINGS_ERR_BELOW_MIN 202    /* below the setting's minimum (it is not clamped here) */
#define KILN_EMF_SETTINGS_ERR_ABOVE_MAX 203    /* above the setting's maximum */
#define KILN_EMF_SETTINGS_ERR_OUT_OF_RANGE 204 /* a whole number beyond +-999999999999999 */
#define KILN_EMF_SETTINGS_ERR_NOT_SWITCH 205   /* a bool setting got something but 1/0, true/false, yes/no, on/off */
#define KILN_EMF_SETTINGS_ERR_NOT_CHOICE 206   /* a choice setting got no index and no label of its choices */
#define KILN_EMF_SETTINGS_ERR_NOT_OPTION 207   /* a select setting got no value and no label of its options */
#define KILN_EMF_SETTINGS_ERR_NOT_COLOR 208    /* a color setting got no #rgb or #rrggbb */
#define KILN_EMF_SETTINGS_ERR_LINE_BREAK 209   /* a text or keybind value with a line break or a NUL */
#define KILN_EMF_SETTINGS_ERR_TOO_LONG 210     /* a text longer than the setting takes (and no value past 4096 bytes) */
#define KILN_EMF_SETTINGS_ERR_NO_SUCH_SETTING 211 /* the mod has no setting of that key */
#define KILN_EMF_SETTINGS_ERR_SWITCH_KEY 212   /* "enabled": the mod's switch is not set here (the Mods page owns it) */

typedef struct KilnEmfSettingsApi {
    KilnServiceHeader header; /* { sizeof(KilnEmfSettingsApi), KILN_EMF_SETTINGS_VERSION } */

    /* Sets one value by kiln-emf's rules (settings.cpp set_locked): checked and normalized as setting_set does (out of range
     * is refused, not clamped), stored, written to the ini and queued for on_setting_changed. The value is in stored form:
     * 1/0, a number, a choice's index, a select's option, #rrggbb, a key name, a text as it is (no command line rules).
     * The key matches exactly or, failing that, ignoring case; the mod's case is free. A value equal to the stored one is KILN_OK and changes
     * nothing (the generation stays).
     *
     * Locked (KILN_ERR_UNAVAILABLE): while no server world runs in this process (a main menu, a loading screen, a guest in
     * someone else's world) only a mod whose side is "client" can be set; a mod of side "server", "both" or none given is
     * locked. With a server world running here (a hosted world, also paused, or a dedicated server) every mod can be set.
     *
     * why: the refusal in English for the log, or null. At most why_size bytes with a NUL; empty on KILN_OK. The game's
     * language is the caller's: it maps the code to its own text. */
    KilnResult(KILN_CALL* set)(KilnStr mod, KilnStr key, KilnStr value, char* why, uint32_t why_size);

    /* The value kiln-emf holds now (the store, not the ini file), in stored form, bytes without a NUL (a NUL is added when
     * size > *out_len). KILN_OK with *out_len 0: a declared setting whose value is empty. KILN_ERR_NOT_FOUND: no such loaded mod
     * or setting (`enabled` is not served here). KILN_ERR_BUFFER_TOO_SMALL: *out_len is the length needed, buf is
     * untouched. KILN_ERR_INVALID_ARGUMENT: an empty or overlong mod or key, or out_len null. */
    KilnResult(KILN_CALL* get)(KilnStr mod, KilnStr key, char* buf, uint32_t size, uint32_t* out_len);

    /* Goes up by one whenever a setting's stored value changes or a setting is declared (a mod's setting_set, the `set`
     * command, `set` above, a mod's load), and when loaded mods are published or withdrawn. It starts at 0.
     * A lock-free read: the render thread may call it every frame. */
    uint32_t(KILN_CALL* generation)(void);
} KilnEmfSettingsApi;

namespace kemf {
const KilnEmfSettingsApi* settings_service();  // settings.cpp
void settings_service_sync(bool running);
}
