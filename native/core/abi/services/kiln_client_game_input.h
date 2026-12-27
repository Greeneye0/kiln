/* SPDX-License-Identifier: MIT
 * kiln.client.game_input v3 (v1 since 0.2.0-dev.31.30, mod API 0.2.28; v2 hold since 0.2.0-dev.32.16; v3 plays since
 * 0.2.0-dev.33.18): the local player's game actions as the game client resolved them, a way to press or release them for
 * one input sample, and plays: presses, holds, releases, a direction and the action bar's slot from a mod's own code, each
 * with its own result. Managed face: Kiln.GameInput (Kiln.Client).
 * docs/kiln/services/client.md "Game input"; the game side: docs/re/game-input.md.
 *
 * Where it reads and writes. The game client's local input writer fills the local player's keen::ecs::ClientPlayerInput
 * once per client world step on the main thread, after its own key binding, controller mapping and menu contexts: its
 * 64-bit digitalInput (+0x3a8, keen::ecs::PlayerDigitalInput, one bit per keen::ecs::PlayerInputType) is what the
 * simulation and the outbound input message then use. Kiln observes the writer right after that field is written (the
 * same kiln.hooks link kiln.client's building input uses, sigdb client.input_observation) and before the input message
 * copies it. Each visit is one sample: Kiln decodes the actions below, publishes them for `last`, and, while the gates
 * below are open, asks the subscribers, which may press or release actions for that sample; Kiln writes the result into
 * the same field. So rebinding, controllers and the game's own menu handling come for free, and nothing polls the
 * keyboard.
 *
 * The gates (a sample whose gate is not OPEN asks no subscriber and changes nothing): a world is in play (kiln.ui's
 * screen state PLAY), no game screen but the in-game HUD is open (menus, inventory, map, chat, dialogs: kiln.ui's
 * hud_screen is not 1), neither Kiln's menu nor a Kiln window has the input (kiln.ui's status: menu_open, capturing),
 * and the game window is the foreground window. They are read at each client world Pre (one step before the sample).
 * Without kiln.ui's screen state (kiln-ui.dll missing, or its feature ui.screens off on the build) the gate is UNKNOWN
 * and subscribers are never asked.
 *
 * Stale presses. When the game skips its writer for a step (blocked input), its input message still sends the record as
 * last written. Kiln clears the bits it pressed itself in the last sample before that message copies the record, when
 * the record, the local entity, the client session and the whole digitalInput word are still as Kiln left them and the
 * message's step is not the sample's (a mid link in the input message, sigdb client.game_input_sites). Always on; nothing for
 * a subscriber to do.
 *
 * The actions (KILN_GAME_ACTION_*; bit (1u << action) in held, pressed, press and release). Each is a set of the game's
 * own PlayerInputType bits: "down" are the bits that mean its input is held, "family" every bit the game derives from
 * that input (tap, hold, release). IsHeld: any "down" bit set. Press: clear the family, then set "down". Release: clear
 * the family. PRIMARY_ATTACK down MainhandAction (0), RangedCombatShoot (51), RangedCombatShoot_Tap (52), family adds
 * MainhandAction_Tap/_Hold/_Release (1-3); SECONDARY_ATTACK RangedCombatArm (50), or the item's other aim input ("The
 * aim" below); BLOCK Block (30); DODGE Evade (31);
 * JUMP Jump (32); INTERACT ContextualAction (5), family adds ContextualAction_Tap/_Hold (6, 7); since 0.2.0-dev.32.37
 * SNEAK Sneak (55; the key as held: the game's sneak toggle setting is evaluated after it); since 0.2.0-dev.33.4 SPRINT
 * Sprint (53; the key as held); since 0.2.0-dev.33.18 SPECIAL the weapon's special SpecialAbility (9), family adds
 * SpecialAbility_Tap/_Hold (10, 11); since 1.0 GLIDE the glider's Glider (37; with the game's own bindings the jump key
 * gives JUMP and GLIDE together) and SECONDARY_BUTTON, the right mouse button and the pad's aim trigger as themselves:
 * with keyboard and mouse (the record's inputMode) Block (30, the right mouse button unless the player bound Block
 * elsewhere), with a controller RangedCombatArm (the trigger), whatever is in hand; decided at each sample. A build whose
 * reflection lacks inputMode has no bits for it. The bit numbers are the build's, read by name from its reflection
 * (client 26430625's above; 27054636: RangedCombatArm 51, Shoot 52, _Tap 53, Sprint 54, Sneak 56). A build without an action's names has
 * none of its bits: it is never held there, and pressing it changes nothing (a play refuses it: UNSUPPORTED). Append
 * only.
 *
 * The aim (SECONDARY_ATTACK; since 0.2.0-dev.33.22, docs/re/game-input.md "Aiming"). With keyboard and mouse (the record's
 * inputMode) and a bow, a staff or a wand in hand (equipment slot RangeWeapon 5 or MidRangeWeapon 4), the game aims that
 * item by Block, the right mouse button by default: there SECONDARY_ATTACK's down bit is Block and its family Block and
 * RangedCombatArm, and it is held while either is down (BLOCK is then held by Block too, as before). With a controller, or
 * with anything else in hand, it is RangedCombatArm. Decided at each sample, so a hold goes on when the item or the device
 * changes. The player may have set either input to toggle (the record's toggleConfig): the game then turns each press into
 * on or off, and no release ends it. So while Kiln presses RangedCombatArm or Block (a play, a subscriber or a repeat, by
 * either action), and for the 8 samples after, Kiln takes that bit out of the sample's toggleConfig: the input is as held
 * as Kiln's press and ends with it, however that ended. The game writes the player's setting anew at every sample. A build
 * whose reflection lacks inputMode or toggleConfig keeps RangedCombatArm, or the toggle.
 *
 * Held item (held_kind, held_item). The game's held item is the one its writer looks up for the step (the play state's
 * held item id). Its slot comes from kiln.items' catalog, and since 0.2.0-dev.33.22, where that does not know the item (it is
 * the server world's: empty on a client that joined a server), from the client world's own item registry; until then
 * held_kind was NONE there. Equipment slot MeleeWeapon (1) is MELEE, Tool (2) is TOOL,
 * RangeWeapon (5) is BOW when the game's ranged weapon state (keen::ecs::NetworkRangedWeapon of the local player in
 * the client world) holds that item as a bow (weaponType 0), and otherwise when the item's name has "Bow" in it while
 * that state holds another item; staffs and wands, and everything else, are NONE.
 * BOW_DRAWN: held_kind BOW, that state holds the item, its currentState is AimAndCharge (2), and the client world's time
 * (step x period, as the game's own getter) minus stateStartTime has reached weaponParameters.chargeDuration, the
 * effective duration the game copied at the draw's start (skills and kiln.combat's action speed included).
 *
 * Threads. last, subscribe, repeat, unsubscribe, hold, subscribe2, play, play_step: any thread. Subscribers and repeat conditions run on the game's main
 * thread inside the input writer: decide at once, no waiting, no game calls, no Kiln calls that wait. They are asked in
 * the order they subscribed; Press after Release of the same action (or the other way round) keeps the later one. A
 * structured exception in fn or cond removes that subscription (logged). unsubscribe returns once a call in flight has
 * ended (from inside a callback it marks it and returns at once). A revoked owner's subscriptions end.
 *
 * Lazy hooks: nothing is hooked at the start. The first last, subscribe or repeat of the process installs the two mid
 * links (the observation, shared with building input, and the message guard); a game without a mod that uses game input
 * never has them. An install refused because some thread could not be checked is tried again by a later call (three
 * attempts in all).
 *
 * The capability row client.game_input: the game client, kiln.client.game_input started, sigdb client.input_observation
 * and client.game_input_sites resolved on this build, and no failed install. Off: every member answers KILN_ERR_UNAVAILABLE
 * (on a dedicated server always).
 *
 * Holds (v2, since 0.2.0-dev.32.16; Kiln.ToolInput's game side). hold(owner, hold, out) keeps something from the game at
 * every sample whose gate is OPEN, until unsubscribe(handle) or the owner is revoked, without a call per sample:
 *  - hold->release: actions released at every sample (their families cleared, as a subscriber's release), after every
 *    subscriber and repeat, so a hold wins over a press;
 *  - KILN_GAME_HOLD_ACTIONBAR: the action bar's (hotbar's) selection input. The game's input sample zeroes the record's
 *    keen::ecs::ClientPlayerInput.clientOnlyPlayerInput.actionbarSelection and fills it from its mapped actions (previous /
 *    next slot, the mouse wheel by default, as a relative step; a slot key as an absolute slot); after the input message
 *    the client frame's input action writer turns it into the slot change it sends. Kiln writes the game's own zero there at
 *    the sample, so the selected slot does not change from the wheel, the slot keys or a pad, whatever the player bound.
 *    Since 1.0.0 the hold also covers the bar's page: the game's swap to the other bar does not go through that field, so
 *    the action-bar update's question about it is answered "no" while a hold asks, and a swap key held past the hold's end
 *    stays without effect until it is let go. That part is the row client.actionbar_page_hold (sigdb
 *    client.actionbar_page); off, only the page can still change.
 *    Its row is client.actionbar_hold: client.game_input, sigdb client.actionbar_input (the field captured from the fill's
 *    call and the writer's read), and the capture equal to the build's reflection (checked at the first use).
 * Holds count toward the 64 subscriptions. On a closed gate nothing is held (the game's menus, Kiln's UI, focus).
 *
 * While unfocused (v3, since 0.2.0-dev.33.18). A subscription made with subscribe2(..., KILN_GAME_INPUT_WHILE_UNFOCUSED,
 * ...) and a play made with that flag are also asked at samples whose only closed gate is UNFOCUSED (the game window is
 * not the foreground window); sample->gate says which. Every other gate still closes them (no world, a game screen,
 * Kiln's UI), and nothing else changes: subscribe, repeat and hold keep the focus gate, and so does every Kiln key
 * handler bound to a real key. Any mod may ask; it is the mod's own presses that run, never the keyboard's.
 *
 * Plays (v3, since 0.2.0-dev.33.18). play(owner, flags, done, out) gives a handle; play_step(handle, step, user, out_now)
 * queues one step, and its result comes once, to done(result, user): on the game's main thread (the same rules as a
 * subscriber: decide at once, no waiting), except the ENDED results of unsubscribe(play), which come on the thread that
 * called it, before it returns. The steps:
 *  - PRESS: the action down for step->samples samples (0 = 1), then up at the next sample. Completes at that up sample.
 *  - HOLD: the action down from the next open sample until a RELEASE step of this play (or until something ends it: then
 *    its result is REFUSED with the reason). Completes when the hold ends.
 *  - RELEASE: the up sample of a HOLD of this play. Completes at that sample (the HOLD with it). A RELEASE queued behind
 *    a PRESS of the same action runs after the PRESS has gone up: NOT_DOWN.
 *  - SELECT: the action bar's selection input for one sample, as the game's own fill writes it: step->slot an absolute
 *    slot (0 = the bar's first, keen::ecs::SelectionInput isAbsolute), or with KILN_GAME_STEP_RELATIVE a step (+1 the
 *    next slot, -1 the previous, as a mouse wheel notch). The game clamps or wraps it inside the bar's page.
 *  - SELECT_AMMO (since 0.2.0-dev.33.22; an older Kiln answers INVALID_ARGUMENT): the ammunition's selection input for one
 *    sample, as the game's own fill writes it (docs/re/game-input.md "The ammunition's selection"): the spell of a staff in
 *    hand, the arrow of a bow, the bait of a fishing rod, the material of a building item. step->slot is the entry's place
 *    in the list the game shows for that item (0 = the first; keen::ecs::SelectionInput isAbsolute), or with
 *    KILN_GAME_STEP_RELATIVE a step (+1 the next, -1 the previous), which the game wraps. The game ignores a place past the
 *    list's end, and a relative step of a spell or an arrow while the weapon is not raised; ACCEPTED says the input was
 *    sent, not that the choice changed.
 * Down and up are what the game's own input mapper gives a real key (docs/re/game-input.md "Holds, taps and releases"):
 * while down, the action's down bits, and its Hold bits once it has been down longer than the game's hold time (0.25 s
 * for PRIMARY_ATTACK's MainhandAction_Hold, 0.6 s for INTERACT's and SPECIAL's); at the up sample, its Release bits
 * (MainhandAction_Release) and, when it was down no longer than the game's tap time (the same numbers), its Tap bits
 * (MainhandAction_Tap, ContextualAction_Tap, SpecialAbility_Tap). The game's mapper keeps Tap and Release up for 0.25 s
 * after the key goes up unless the game uses them; a play keeps them for that one up sample. Steps of one action run in
 * the order they were queued, each when the one before it has completed; steps of different actions run side by side.
 * The first use puts Kiln's hooks in, so a play's first steps can come before the session's first sample. They wait for it
 * (since 0.2.0-dev.33.24; before, they were refused NO_PLAYER at once): the first starts at that sample, each later one as
 * long after it as it was queued after it, and nothing queued after them starts before them. A step that gets no sample
 * for about a second (no local player in the client world yet) ends REFUSED NO_PLAYER through done.
 * KILN_GAME_STEP_STICK on a PRESS or HOLD writes the movement stick (keen::ecs::ClientPlayerInputData.movementStick, the
 * input the game turns into the character's move input: x right, y forward, from the camera, each -1..1) while that step
 * keeps the action down, in place of the keys' own (a direction for DODGE: Evade with the stick held that way, as a real
 * player does); a later step's stick wins. Its row is client.game_input_stick (sigdb client.movement_input).
 * At each sample Kiln writes what the subscribers and repeats asked, then the plays (each over the families of the
 * actions it is playing), then the holds' releases (a hold wins: a play's step of an action a hold releases is refused
 * BLOCKED). Two plays of one action at one sample are two keys bound to it: down while either keeps it down (each adds
 * its own hold bits); the other's up sample then writes nothing and its step is refused CHANGED, as is a SELECT (or
 * SELECT_AMMO) whose selection a later play's replaced. The stale press guard covers plays too: when the game skips its
 * writer for a step, Kiln's down bits, stick and selection are taken back out of that message, and the play's steps
 * that were down end REFUSED SKIPPED. Nothing a play does stays behind: a closed gate, the end of the client session, a
 * new local player, unsubscribe and a revoked owner end every step (a down action goes up at once: Kiln stops writing
 * it). A play counts toward the 64 subscriptions and keeps up to KILN_GAME_PLAY_MAX_STEPS unfinished steps.
 * Tap or hold (since 1.0). tap_or_hold(owner, cfg, cond, decided, user, out) splits one input of the player's into two:
 * cfg->source names the actions that input carries (JUMP and GLIDE for the jump key in the air). When every one of them
 * goes down at the same sample, and cond (NULL: always) says so, Kiln keeps the source actions from the game until it is
 * decided: let go before hold_ms, a TAP, cfg->tap's actions pressed for one sample; still down at hold_ms, a HOLD,
 * cfg->hold's actions pressed for one sample and the source kept from the game until the input is let go. decided (may be
 * NULL) hears which, on the game's main thread like a subscriber. tap_gap_ms delays a tap until cfg->tap's actions have
 * not been down for that long (the game takes a new jump only 200 ms after the last). cond is asked at every sample but
 * those of a decided hold: false leaves the input as the player gives it and forgets a press not decided yet, as a closed
 * gate does. A decided hold keeps the source back until it is let go whatever cond would say (the hold may have changed
 * it), so the game never sees a second press. It reads the player's own input, before the subscribers; a hold's release still wins over the tap. Of two that share a source action
 * the newest whose cond says so decides; the other one waits. Ends with unsubscribe or the owner's revocation; nothing of
 * it stays behind.
 *
 * Movement (since 1.0). movement(out) reads the movement input (keen::ecs::ClientPlayerInputData.movementStick: x right,
 * y forward, from the camera) at the newest sample: the player's own, and what the game goes on with. A mod replaces it
 * with a kiln.ui.input share (KILN_UI_SHARE_MOVEMENT), which this service reads at each client world Pre; a play's stick
 * yields to it. The stick is read from the first movement() call on (zeros until the next sample) and while a movement
 * share is live; until then it is not read.
 *
 * The result (KilnGameInputResult): ACCEPTED when the step's last sample was written and the game's input message for
 * that sample copied it unchanged (KILN_GAME_RESULT_UNCHECKED: that message was not seen, the next sample came first);
 * else REFUSED and why (KILN_GAME_REFUSED_*), with the gate of the sample that decided it.
 */
#ifndef KILN_CLIENT_GAME_INPUT_H
#define KILN_CLIENT_GAME_INPUT_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_CLIENT_GAME_INPUT_SERVICE "kiln.client.game_input"
#define KILN_CLIENT_GAME_INPUT_VERSION 5u

/* A sample older than this (at last) is STALE: about 15 client steps at 60 Hz. */
#define KILN_GAME_INPUT_FRESH_NS 250000000ull
/* repeat's interval is at least this (smaller values are raised to it). */
#define KILN_GAME_INPUT_MIN_REPEAT_MS 50u

/* Kiln.GameAction. Append only. */
enum {
    KILN_GAME_ACTION_PRIMARY_ATTACK = 0,
    KILN_GAME_ACTION_SECONDARY_ATTACK = 1,
    KILN_GAME_ACTION_BLOCK = 2,
    KILN_GAME_ACTION_DODGE = 3,
    KILN_GAME_ACTION_JUMP = 4,
    KILN_GAME_ACTION_INTERACT = 5,
    KILN_GAME_ACTION_SNEAK = 6, /* since 0.2.0-dev.32.37 */
    KILN_GAME_ACTION_SPRINT = 7, /* since 0.2.0-dev.33.4 */
    KILN_GAME_ACTION_SPECIAL = 8, /* since 0.2.0-dev.33.18: the weapon's special (SpecialAbility) */
    KILN_GAME_ACTION_GLIDE = 9,   /* since 1.0: the glider (Glider) */
    KILN_GAME_ACTION_SECONDARY_BUTTON = 10, /* since 0.2.0-dev.33.37: Block's input with keyboard and mouse, the pad's aim trigger */
    KILN_GAME_ACTION_COUNT = 11,
};

/* KilnGameInputSample.held_kind: Kiln.ActionKind's numbers (kiln.combat's action speed uses the same), or NONE. */
enum {
    KILN_GAME_HELD_NONE = -1,
    KILN_GAME_HELD_MELEE = 0,
    KILN_GAME_HELD_BOW = 1,
    KILN_GAME_HELD_TOOL = 2,
};

/* KilnGameInputSample.flags */
enum {
    KILN_GAME_INPUT_BOW_DRAWN = 1u, /* a bow draw has reached its effective charge duration (above) */
};

/* KilnGameInputSample.gate: why subscribers are (not) asked at this sample */
enum {
    KILN_GAME_INPUT_GATE_OPEN = 0,
    KILN_GAME_INPUT_GATE_NOT_PLAYING = 1, /* no world in play (main menu, loading, the game's UI not in play) */
    KILN_GAME_INPUT_GATE_GAME_MENU = 2,   /* a game screen other than the in-game HUD has the input (menus, map, chat) */
    KILN_GAME_INPUT_GATE_KILN_UI = 3,     /* Kiln's menu or a Kiln window has the input */
    KILN_GAME_INPUT_GATE_UNFOCUSED = 4,   /* the game window is not the foreground window */
    KILN_GAME_INPUT_GATE_UNKNOWN = 5,     /* kiln.ui's screen state is not available here: never open */
};

/* KilnGameInputHold.flags (v2) */
enum {
    KILN_GAME_HOLD_ACTIONBAR = 1u, /* the action bar's selection input (above): the selected slot does not change */
};

/* KilnGameInputTapHoldFn's decision (since 1.0) */
enum {
    KILN_GAME_TAP = 1u,
    KILN_GAME_HOLD = 2u,
};

/* KilnGameInputMovement.flags (since 1.0) */
enum {
    KILN_GAME_MOVEMENT_SHARED = 1u, /* a kiln.ui.input movement share replaces it */
};

/* subscribe2() and play() flags (v3) */
enum {
    KILN_GAME_INPUT_WHILE_UNFOCUSED = 1u, /* also asked when the only closed gate is UNFOCUSED (above) */
};

/* KilnGameInputStep.kind (v3) */
enum {
    KILN_GAME_STEP_PRESS = 1,   /* down for `samples` samples (0 = 1), then up */
    KILN_GAME_STEP_HOLD = 2,    /* down until a RELEASE of this play */
    KILN_GAME_STEP_RELEASE = 3, /* up: ends this play's HOLD of the action */
    KILN_GAME_STEP_SELECT = 4,  /* the action bar's selection input for one sample (slot) */
    KILN_GAME_STEP_SELECT_AMMO = 5, /* since 0.2.0-dev.33.22: the ammunition's (spell, arrow, bait) for one sample (slot) */
};

/* KilnGameInputStep.flags (v3) */
enum {
    KILN_GAME_STEP_STICK = 1u,    /* PRESS, HOLD: the movement stick (stick_x, stick_y) while the action is down */
    KILN_GAME_STEP_RELATIVE = 2u, /* SELECT, SELECT_AMMO: slot is a step (+ next, - previous), not an absolute slot */
};

/* KilnGameInputResult.status (v3) */
enum {
    KILN_GAME_RESULT_QUEUED = 1,   /* play_step's out_now only: queued, done comes once with the result */
    KILN_GAME_RESULT_ACCEPTED = 2, /* written, and the game's input message took it as written */
    KILN_GAME_RESULT_REFUSED = 3,  /* not (or not all) played: reason says why */
};

/* KilnGameInputResult.reason when REFUSED (v3) */
enum {
    KILN_GAME_REFUSED_NONE = 0,
    KILN_GAME_REFUSED_GATE = 1,        /* a gate is closed (result.gate says which; UNFOCUSED without the play's flag) */
    KILN_GAME_REFUSED_SKIPPED = 2,     /* a sample of it was not written (the game skipped its writer, or Kiln's list
                                        * was busy): the game saw the action go up early */
    KILN_GAME_REFUSED_CHANGED = 3,     /* the game did not get what the step asked for: the record changed under it before
                                        * the input message copied it, or another play kept the action down (or chose
                                        * another slot) at that sample */
    KILN_GAME_REFUSED_NO_PLAYER = 4,   /* no local player in a live client session, or it changed */
    KILN_GAME_REFUSED_WORLD_ENDED = 5, /* the client session ended */
    KILN_GAME_REFUSED_ENDED = 6,       /* the play ended (unsubscribe) first */
    KILN_GAME_REFUSED_UNSUPPORTED = 7, /* not on this game build: the action's names, the stick (row
                                        * client.game_input_stick), the action bar (row client.actionbar_hold) or the
                                        * ammunition's selection (not in the build's reflection) */
    KILN_GAME_REFUSED_BLOCKED = 8,     /* a hold (KilnGameInputHold, Kiln.ToolInput) releases that action or holds the action bar */
    KILN_GAME_REFUSED_DOWN = 9,        /* PRESS or HOLD of an action this play holds down: RELEASE it first */
    KILN_GAME_REFUSED_NOT_DOWN = 10,   /* RELEASE of an action this play does not hold down */
    KILN_GAME_REFUSED_FAULT = 11,      /* the game's record could not be read or written */
    /* 12 is reserved: managed GameInputRefusal.NotListed (Kiln.Ui's play.SelectAmmoItem(ItemId): the item is not in
     * the list), decided before any step is queued. Native never answers it. */
};

/* KilnGameInputResult.flags (v3) */
enum {
    KILN_GAME_RESULT_UNCHECKED = 1u, /* ACCEPTED, but the input message of its last sample was not seen */
};

/* Unfinished steps one play keeps (queued and running). */
#define KILN_GAME_PLAY_MAX_STEPS 16u
/* PRESS's samples is at most this (about 10 minutes at 60 samples a second). */
#define KILN_GAME_PLAY_MAX_SAMPLES 36000u

/* last()'s *out_reason. NONE: a fresh sample of the live client session. */
enum {
    KILN_GAME_INPUT_REASON_NONE = 0,
    KILN_GAME_INPUT_REASON_NO_SAMPLE = 1, /* nothing in this client session yet (out zeroed but size) */
    KILN_GAME_INPUT_REASON_STALE = 2,     /* out holds the newest sample, older than KILN_GAME_INPUT_FRESH_NS */
};

typedef struct KilnGameInputSample {
    uint32_t size;           /* set by the caller of last: sizeof(KilnGameInputSample) */
    KilnEntity player;       /* the local player's entity */
    uint32_t client_session; /* KilnClientState.client_session of the sample */
    uint32_t step;           /* the game's input version: the client world's step it stamps the input with */
    uint32_t held;           /* actions held as the game sampled them (before any subscriber) */
    uint32_t pressed;        /* actions held now and not at the previous sample of the session */
    uint32_t press;          /* a subscriber's answer: actions to press for this sample (0 in last) */
    uint32_t release;        /* a subscriber's answer: actions to release for this sample (0 in last) */
    int32_t held_kind;       /* KILN_GAME_HELD_* */
    uint32_t held_item;      /* the game's held item (keen::ItemId), 0 = none */
    uint32_t flags;          /* KILN_GAME_INPUT_* */
    uint32_t gate;           /* KILN_GAME_INPUT_GATE_* at this sample */
    uint64_t digital;        /* the game's digitalInput word as it sampled it */
    uint64_t sequence;       /* samples since the game started; never 0 for a sample */
    uint64_t age_ns;         /* last only: the sample's age, monotonic nanoseconds */
} KilnGameInputSample;       /* 72 bytes */

/* What hold() keeps from the game (v2). */
typedef struct KilnGameInputHold {
    uint32_t size;     /* sizeof(KilnGameInputHold) */
    uint32_t flags;    /* KILN_GAME_HOLD_* */
    uint32_t release;  /* actions (1u << KILN_GAME_ACTION_*) released at every sample */
    uint32_t reserved; /* 0 */
} KilnGameInputHold;   /* 16 bytes */

/* tap_or_hold() (since 1.0). */
typedef struct KilnGameInputTapHold {
    uint32_t size;       /* sizeof(KilnGameInputTapHold) */
    uint32_t source;     /* actions (1u << KILN_GAME_ACTION_*) the player's one input carries: at least one */
    uint32_t tap;        /* actions pressed for one sample on a tap (0: none) */
    uint32_t hold;       /* actions pressed for one sample on a hold (0: none) */
    uint32_t hold_ms;    /* held this long: a hold (0 = 250; at most 10000) */
    uint32_t tap_gap_ms; /* a tap waits until tap's actions have not been down this long (0: no wait; at most 10000) */
} KilnGameInputTapHold;  /* 24 bytes */

/* movement() (since 1.0): x right, y forward, from the camera, each -1..1. */
typedef struct KilnGameInputMovement {
    uint32_t size;            /* set by the caller: sizeof(KilnGameInputMovement) */
    uint32_t flags;           /* KILN_GAME_MOVEMENT_* */
    float player_x, player_y; /* as the player gives it */
    float game_x, game_y;     /* as the game goes on with it */
} KilnGameInputMovement;      /* 24 bytes */

/* One step of a play (v3). */
typedef struct KilnGameInputStep {
    uint32_t size;    /* sizeof(KilnGameInputStep) */
    uint32_t kind;    /* KILN_GAME_STEP_* */
    uint32_t action;  /* KILN_GAME_ACTION_* (PRESS, HOLD, RELEASE; 0 for SELECT and SELECT_AMMO) */
    uint32_t samples; /* PRESS: samples the action stays down (0 = 1, at most KILN_GAME_PLAY_MAX_SAMPLES); else 0 */
    uint32_t flags;   /* KILN_GAME_STEP_* flags */
    int32_t slot;     /* SELECT, SELECT_AMMO: the slot (0..127), or with RELATIVE the step (-128..127, not 0); else 0 */
    float stick_x;    /* STICK: the movement stick, -1 (left) .. 1 (right); else 0 */
    float stick_y;    /* STICK: -1 (back) .. 1 (forward); else 0 */
} KilnGameInputStep;  /* 32 bytes */

/* A step's result (v3). */
typedef struct KilnGameInputResult {
    uint32_t size;       /* set by the caller of play_step for out_now: sizeof(KilnGameInputResult) */
    uint32_t status;     /* KILN_GAME_RESULT_QUEUED / ACCEPTED / REFUSED */
    uint32_t reason;     /* KILN_GAME_REFUSED_* (REFUSED only) */
    uint32_t gate;       /* KILN_GAME_INPUT_GATE_* at the sample that decided it (refused at once: the gate then) */
    uint32_t flags;      /* KILN_GAME_RESULT_UNCHECKED */
    uint32_t samples;    /* samples Kiln wrote for it (down samples and the up sample) */
    uint32_t first_step; /* the game's input version (KilnGameInputSample.step) of its first written sample, 0 none */
    uint32_t last_step;  /* ... and of its last one */
    uint64_t first_sequence; /* KilnGameInputSample.sequence of its first written sample, 0 none */
    uint64_t last_sequence;  /* ... and of the sample that decided it */
} KilnGameInputResult;       /* 48 bytes */

/* A play's step is decided (v3): once per queued step, on the game's main thread (the subscriber rules above). result
 * lives for the call. */
typedef void(KILN_CALL* KilnGameInputDoneFn)(const KilnGameInputResult* result, void* user);

/* A subscriber: may change sample->press and sample->release (other fields are ignored on return); a bit left in both
 * is released. */
typedef void(KILN_CALL* KilnGameInputFn)(KilnGameInputSample* sample, void* user);
/* A repeat's condition: true while it repeats. */
typedef bool(KILN_CALL* KilnGameInputCondFn)(const KilnGameInputSample* sample, void* user);
/* A tap or hold was decided (since 1.0): decision is KILN_GAME_TAP or KILN_GAME_HOLD. sample lives for the call. */
typedef void(KILN_CALL* KilnGameInputTapHoldFn)(uint32_t decision, const KilnGameInputSample* sample, void* user);

typedef struct KilnClientGameInputApi {
    KilnServiceHeader header; /* { sizeof(KilnClientGameInputApi), KILN_CLIENT_GAME_INPUT_VERSION }; append-only */
    /* The newest sample into *out (out->size >= sizeof(KilnGameInputSample)); *out_reason (may be NULL) says whether it
     * is fresh. The first call of the process installs the hooks and answers NO_SAMPLE. INVALID_ARGUMENT: out NULL or
     * short; UNAVAILABLE: the row client.game_input is off. */
    KilnResult(KILN_CALL* last)(KilnGameInputSample* out, uint32_t* out_reason);
    /* fn(sample, user) at every sample whose gate is OPEN, until unsubscribe or the owner is revoked. INVALID_ARGUMENT:
     * owner 0 or no fn; REVOKED: the owner is revoked; UNAVAILABLE: the row is off or the hooks could not go in (yet);
     * BUFFER_TOO_SMALL: 64 subscriptions (subscribe and repeat together) already. */
    KilnResult(KILN_CALL* subscribe)(KilnOwner owner, KilnGameInputFn fn, void* user, KilnHandle* out);
    /* Presses `action` for one sample and releases it at the following ones, again every interval_ms (raised to
     * KILN_GAME_INPUT_MIN_REPEAT_MS), while cond(sample, user) is true (cond NULL: while the game samples the action as
     * held) and the gate is OPEN. While cond is false, or the gate is closed, it writes nothing and starts again from a
     * press when cond turns true; a new client session starts it again too. Errors as subscribe; INVALID_ARGUMENT also for
     * an action of KILN_GAME_ACTION_COUNT or more. Repeats are asked after the subscribers that came before them. */
    KilnResult(KILN_CALL* repeat)(KilnOwner owner, uint32_t action, uint32_t interval_ms, KilnGameInputCondFn cond,
                                  void* user, KilnHandle* out);
    /* Ends a subscribe, repeat or hold. NOT_FOUND: not one (or already ended). */
    KilnResult(KILN_CALL* unsubscribe)(KilnHandle handle);
    /* v2: holds *hold (above) until unsubscribe(*out) or the owner is revoked. INVALID_ARGUMENT: owner 0, hold or out
     * NULL, hold->size short, an unknown flag or action, reserved not 0, or nothing to hold; REVOKED: the owner is revoked;
     * UNAVAILABLE: the row client.game_input is off or its hooks could not go in (yet), or KILN_GAME_HOLD_ACTIONBAR while
     * the row client.actionbar_hold is off; BUFFER_TOO_SMALL: 64 subscriptions already. */
    KilnResult(KILN_CALL* hold)(KilnOwner owner, const KilnGameInputHold* hold, KilnHandle* out);
    /* v3: subscribe with flags (KILN_GAME_INPUT_WHILE_UNFOCUSED, or 0: subscribe itself). INVALID_ARGUMENT also for an
     * unknown flag; otherwise as subscribe. */
    KilnResult(KILN_CALL* subscribe2)(KilnOwner owner, uint32_t flags, KilnGameInputFn fn, void* user, KilnHandle* out);
    /* v3: a play (above): steps queued with play_step, each decided once through done, until unsubscribe(*out) (its
     * unfinished steps: REFUSED ENDED, through done, before unsubscribe returns) or the owner is revoked (they end without
     * a call). flags: KILN_GAME_INPUT_WHILE_UNFOCUSED or 0. Errors as subscribe (INVALID_ARGUMENT: no done, an unknown
     * flag). */
    KilnResult(KILN_CALL* play)(KilnOwner owner, uint32_t flags, KilnGameInputDoneFn done, KilnHandle* out);
    /* v3: queues *step on the play `play`. KILN_OK and out_now->status QUEUED: done(result, user) comes once, later. KILN_OK
     * and REFUSED: refused at once (NO_PLAYER: no live client session; UNSUPPORTED: not on this build); done is not
     * called for it. INVALID_ARGUMENT: step or out_now NULL or short, an unknown kind, action or flag, a field
     * outside its range (above) or set where its kind takes none, or a stick that is not finite; NOT_FOUND: not a play (or
     * ended); BUFFER_TOO_SMALL: KILN_GAME_PLAY_MAX_STEPS unfinished steps already; UNAVAILABLE: the row client.game_input
     * is off. From inside done or a subscriber it queues for the next sample. */
    KilnResult(KILN_CALL* play_step)(KilnHandle play, const KilnGameInputStep* step, void* user,
                                     KilnGameInputResult* out_now);
    /* v4 (since 0.2.0-dev.33.23; Kiln.Client GameInputPlayer.IsHeld): the actions the play `play` keeps down as of its
     * last sample into *out_down (bit 1u << KILN_GAME_ACTION_*): a PRESS from its first down sample until its up sample, a
     * HOLD from its first down sample until a RELEASE or whatever ends it (a closed gate, the end of the session, a
     * skipped sample, unsubscribe). 0 for a step still waiting for its first sample; the keys' own actions and another
     * play's are not in it. Any thread, also from inside done or a subscriber. *out_down is 0 on every error:
     * INVALID_ARGUMENT: out_down NULL; NOT_FOUND: not a play (or ended); UNAVAILABLE: the row client.game_input is off. */
    KilnResult(KILN_CALL* play_held)(KilnHandle play, uint32_t* out_down);
    /* v5 (since 1.0; Kiln.Client GameInput.IsHeldInGame): the actions down in the input the game goes on with at the
     * newest step into *out_held (bit 1u << KILN_GAME_ACTION_*): the keys as the player holds them, plus every
     * subscriber's, repeat's and play's presses and holds, less what a release or a hold takes away. A step whose writes
     * did not go through counts as the keys alone. 0 without a sample of the live client world within
     * KILN_GAME_INPUT_FRESH_NS. Any thread. Like last, the first call installs the hooks. INVALID_ARGUMENT: out_held
     * NULL; UNAVAILABLE: the row client.game_input is off. */
    KilnResult(KILN_CALL* held_in_game)(uint32_t* out_held);
    /* since 1.0: the movement input at the newest sample into *out (out->size >= sizeof(KilnGameInputMovement)); zeros
     * without a sample of the live client world within KILN_GAME_INPUT_FRESH_NS. Any thread; like last, the first call
     * installs the hooks. INVALID_ARGUMENT: out NULL or short; UNAVAILABLE: the row client.game_input_stick is off. */
    KilnResult(KILN_CALL* movement)(KilnGameInputMovement* out);
    /* since 1.0: tap or hold (above) until unsubscribe(*out) or the owner is revoked. INVALID_ARGUMENT: owner 0, cfg or out
     * NULL, cfg->size short, no source, an unknown action, a time over 10000, or neither tap, hold nor decided; REVOKED;
     * UNAVAILABLE: the row client.game_input is off, its hooks could not go in (yet), or a source action has no bits on
     * this build; BUFFER_TOO_SMALL: 64 subscriptions already. */
    KilnResult(KILN_CALL* tap_or_hold)(KilnOwner owner, const KilnGameInputTapHold* cfg, KilnGameInputCondFn cond,
                                       KilnGameInputTapHoldFn decided, void* user, KilnHandle* out);
} KilnClientGameInputApi;

#ifdef __cplusplus
}
#endif
#ifdef __cplusplus
static_assert(sizeof(KilnGameInputSample) == 72, "KilnGameInputSample is 72 bytes");
static_assert(offsetof(KilnGameInputSample, held_kind) == 32 && offsetof(KilnGameInputSample, digital) == 48 &&
                  offsetof(KilnGameInputSample, sequence) == 56 && offsetof(KilnGameInputSample, age_ns) == 64,
              "KilnGameInputSample layout");
static_assert(sizeof(KilnClientGameInputApi) == 104, "KilnClientGameInputApi is 104 bytes");
static_assert(offsetof(KilnClientGameInputApi, hold) == 40 && offsetof(KilnClientGameInputApi, play_step) == 64 &&
                  offsetof(KilnClientGameInputApi, play_held) == 72 && offsetof(KilnClientGameInputApi, held_in_game) == 80 &&
                  offsetof(KilnClientGameInputApi, movement) == 88 && offsetof(KilnClientGameInputApi, tap_or_hold) == 96,
              "KilnClientGameInputApi layout");
static_assert(sizeof(KilnGameInputTapHold) == 24 && sizeof(KilnGameInputMovement) == 24, "tap or hold and movement");
static_assert(sizeof(KilnGameInputHold) == 16, "KilnGameInputHold is 16 bytes");
static_assert(sizeof(KilnGameInputStep) == 32, "KilnGameInputStep is 32 bytes");
static_assert(sizeof(KilnGameInputResult) == 48 && offsetof(KilnGameInputResult, first_sequence) == 32,
              "KilnGameInputResult is 48 bytes");
#else
_Static_assert(sizeof(KilnGameInputSample) == 72, "KilnGameInputSample is 72 bytes");
_Static_assert(offsetof(KilnGameInputSample, held_kind) == 32 && offsetof(KilnGameInputSample, digital) == 48 &&
                   offsetof(KilnGameInputSample, sequence) == 56 && offsetof(KilnGameInputSample, age_ns) == 64,
               "KilnGameInputSample layout");
_Static_assert(sizeof(KilnClientGameInputApi) == 104, "KilnClientGameInputApi is 104 bytes");
_Static_assert(offsetof(KilnClientGameInputApi, hold) == 40 && offsetof(KilnClientGameInputApi, play_step) == 64 &&
                   offsetof(KilnClientGameInputApi, play_held) == 72 && offsetof(KilnClientGameInputApi, held_in_game) == 80 &&
                   offsetof(KilnClientGameInputApi, movement) == 88 && offsetof(KilnClientGameInputApi, tap_or_hold) == 96,
               "KilnClientGameInputApi layout");
_Static_assert(sizeof(KilnGameInputTapHold) == 24 && sizeof(KilnGameInputMovement) == 24, "tap or hold and movement");
_Static_assert(sizeof(KilnGameInputHold) == 16, "KilnGameInputHold is 16 bytes");
_Static_assert(sizeof(KilnGameInputStep) == 32, "KilnGameInputStep is 32 bytes");
_Static_assert(sizeof(KilnGameInputResult) == 48 && offsetof(KilnGameInputResult, first_sequence) == 32,
               "KilnGameInputResult is 48 bytes");
#endif
#endif
