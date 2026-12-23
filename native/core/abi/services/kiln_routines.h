/* SPDX-License-Identifier: MIT */
/* kiln.routines (kiln-routines.dll), since 0.2.0-dev.31: a villager follows a day plan.
 *
 * A plan is data: windows of the game day, each with one of the game's own villager tasks (idle, roam, sit, inspect,
 * sleep, or "vanilla": the game's own choice), and a fallback. The service hooks the villager worker and its task
 * chooser on the server: when a villager with an assigned plan reaches a decision, the plan's window of the game
 * minute says which task it takes, and the game's own code walks, sits, finds the bed and plays the animations. A
 * villager without a plan, a suspended one, and every call the service does not own run the game's code unchanged.
 * Managed face: Kiln.Blocks (Routines, RoutineBlock). Docs: docs/kiln/services/routines.md.
 *
 * Capability: the sigdb feature routines.decisions (the worker, the chooser, the setters and the context offsets
 * resolved on this build; since 0.2.0-dev.31 also SleepCheck's keep-awake prefix and MarkWritten). Nothing holds it
 * (its game test, 16g-cc16g, is a guided check, not a gate). While it is off no hook is installed and assign / remove /
 * resume answer KILN_ERR_UNAVAILABLE.
 *
 * The plan (assign's plan_json) is exact UTF-8 JSON, format 1:
 *   {"format":1,"key":"<mod>:<name>","planVersion":1,"contentHash":"<sha256 hex>",
 *    "windows":[{"startMinute":360,"endMinute":720,"allDay":false,"priority":0,"task":{"kind":"idle"}}],
 *    "fallback":{"kind":"vanilla"}}
 * Every property once, none unknown, in any order; integers; at most KILN_ROUTINES_MAX_WINDOWS windows; minutes 0..1439
 * with start != end, or allDay with 0 and 0; planVersion >= 1; the fallback is vanilla, idle or roam. contentHash is the
 * SHA-256 (lower-case hex) of the canonical document
 *   {"fallback":{"kind":"…"},"format":1,"planVersion":N,"windows":[{"allDay":…,"endMinute":…,"priority":…,
 *    "startMinute":…,"task":{"kind":"…"}}]}
 * (properties in byte order, no whitespace): a document whose hash is not that of its content is refused.
 * At a decision the window with the highest priority that covers the game minute wins, the first written among equals;
 * end-exclusive; a start after the end runs over midnight; no window: the fallback, as a task.
 *
 * Owners. One routine per villager (NpcId, the FNV-1a-32 of its template GUID): the first accepted assign reserves it;
 * the same owner may replace its plan; another owner's assign, remove or resume completes with ok = 0 and the reason
 * "OwnedBy:<mod>". The mod of an owner is the part of the plan's key before ':': an owner's first assign binds it to
 * that mod, a later plan of another mod from the same owner is KILN_ERR_INVALID_ARGUMENT, and so is a mod another live
 * owner is bound to. The binding ends with revoke_owner. Kiln.Blocks names each mod's owner with claim_mod: a claimed
 * owner's plans must be its own mod's, no other owner may take that mod's plans, and the mod's assignments move to its
 * claimed owner (a reload's new owner). An owner nobody claimed (a native plugin) is bound by its first plan's key
 * until the mod it named is claimed.
 *
 * One completion per change. assign, remove and resume check their arguments, queue the change and give a ticket; a
 * refusal at once (a result other than KILN_OK) makes no ticket and never calls `done`. Queued changes are committed
 * at the server world's next Pre, in order, and each `done` is called exactly once on that step's Post, on the tick
 * thread. ok = 1 says the assignment changed (or already was as asked: then the revision is the old one and no event
 * follows), also when the villager is paused, not in the world, or its first task cannot start: what tasks do later
 * (no seat, no bed, NativeSleepNotCurrentlyAllowed) comes as task events only, never as a second completion.
 * At most KILN_ROUTINES_MAX_QUEUED changes wait at a time; one more is refused with KILN_ERR_BUFFER_TOO_SMALL before
 * anything changed. A world that stops completes what is queued with ok = 0, "WorldStopped". A revoked owner is never
 * called again: its queued changes are dropped and a completion due after its revoke is not delivered ("Revoked",
 * KILN_ROUTINE_REVOKED, stays reserved). The reason string is valid for the callback only.
 *
 * Revisions count the changes of all assignments of the running world, from 1; an assignment's revision is that of its
 * last change.
 *
 * Events (subscribe_events) are JSON documents, called on the tick thread on Post, one per change. Assignment events
 * are never dropped. Task events are buffered per villager, 16 a step: when one villager's task changes more often in
 * one step, the newest change is kept and the ones in between are dropped (counted, and logged once per new count):
 *   {"type":"assignment","before":<snapshot or null>,"after":<snapshot>,"reason":"Assigned","teardown":false}
 *   {"type":"task","npcId":1,"key":"mod:day","planVersion":1,"revision":1,"invocation":7,"windowIndex":0,
 *    "task":"sit","from":"Chosen","to":"Started","reason":null,"teardown":false}
 * A snapshot (also what inspect writes):
 *   {"npcId":1,"owner":"mod","key":"mod:day","planVersion":1,"revision":1,"assignment":"Assigned","windowIndex":0,
 *    "invocation":7,"task":"sit","taskState":"Started","nativeState":5,"lastReason":null,"paused":false}
 * assignment: Assigned, ManualSuspended, PendingSpawn (the villager is not in the world now), Removed.
 * taskState: None, Chosen, Started, Completed, Refused, Suspended. nativeState: keen::active_npc::State (0..17).
 * When the world stops, each assignment gets one event with "teardown":true and after.assignment PendingSpawn, a
 * running task one with to "Suspended" and the reason "WorldStopped"; then the service forgets the world's assignments
 * (they are the caller's to keep and to assign again in the next world).
 *
 * Manual commands (since 0.2.0-dev.31): a Reset or GoTo command the game's villager worker takes for an assigned,
 * active villager (from any source: Kiln's Villager.GoTo/Teleport/Stay/Follow, a native plugin, another loader)
 * suspends its routine: the task in progress ends "Suspended" with the reason "ManualSuspended", and on that step's
 * Post the assignment becomes "ManualSuspended" at a new revision (event reason "ManualSuspended"). The game decides
 * for it until the owner's resume. A command the game ignores suspends nothing.
 *
 * Holds (since 0.2.0-dev.31.33; Kiln.Creatures: Villager.Follow and Villager.GoTo with a hold). While Kiln holds a
 * villager (hold, until release), from the next Pre: at every decision it stands (the game's own Idle, through the
 * game's setters; no roam around home, no seat, no workbench, no socializing chosen, no sleep check), and every SleepCheck
 * outside a decision answers no through the keep-awake prefix (also before its first decision: it may still walk the GoTo
 * that brought it, at night too). Commands it takes are the game's (Kiln's own GoTo among them) and suspend nothing. A
 * routine on a held villager is suspended as by a manual command (event reason "ManualSuspended", lastReason
 * "ManualCommand") and stays so after the release until its owner's resume. What a hold leaves to the game: water, the
 * build cursor, a player's dialogue, a socializing NPC's call while it stands (the game's interrupt pass), and the game's
 * way home beyond the template's max(target radius, bed radius) + 1 m from home (it teleports the villager home and
 * roams: S 0x1fe7c3). A hold makes no event and no completion; a revoked owner's holds go at the next Pre, and a world
 * that stops forgets every hold. At most KILN_ROUTINES_MAX_HOLDS villagers are held at a time.
 *
 * A hold that skips the worker (since 0.2.0-dev.31.33; Kiln.Creatures' villager combat: a villager with a combat body
 * who fights). With KILN_ROUTINES_HOLD_SKIP_WORKER the game's villager worker does not run for the held villager at
 * all, from the next Pre: no command is taken (a Reset or GoTo sent meanwhile is never his; his home stays), no interrupt
 * pass, no state machine, no way home. His DynamicActiveNpcState, NpcCommon and saved home stay as they were; another
 * brain moves him (his enemy brain, through kiln.creatures' villager brain switch). Holding a held villager again sets
 * the hold's flags: without the flag his worker runs again and the hold's plan decides (a Follow's hold that outlives
 * the fight). A release ends both. hold_flags says which flags this kiln.routines takes. A villager seen in another
 * world's copy, or at another address than this step's Pre saw, runs the game's worker as before.
 *
 * A hold that rests the worker (since 1.0; a villager without a combat body whom a mod's own brain drives). With
 * KILN_ROUTINES_HOLD_REST_WORKER the villager is held as above, and while he stands in the game's Idle and nobody wants
 * anything of his worker, the worker does not run, so nothing of it writes beside the brain. It wakes by itself, in the
 * same update, for a Reset or GoTo sent to him (it runs whole, so the command is taken as always: nothing is lost) and
 * while a player talks with him (turning to them, greeting, a conversation). It rests again once he has stood in Idle
 * with no command and no talk for 30 updates in a row (half a second), so commands that follow each other keep it
 * running. While it rests there is no interrupt pass either (water, the build cursor), no way home and no base adoption:
 * the brain walks him. A villager the worker left in another state (a seat, a bed, a walk; also one who has not seen a
 * player since he loaded) is not at rest; the caller gets him up. worker_rests says whether he is.
 * While a control lease (kiln.creature_control) has taken his SteeringAgent the game does not call his worker at all. A
 * villager who was at rest then stays at rest until something wants him: this service looks at his state, at his talk and at
 * the commands sent to him in every step. Such a command is not lost: up to 16 are kept, in their order, and his worker
 * takes them one an update as soon as the game calls it for him again, also when the hold is gone by then; they go with him
 * and with the world. More than 16: the oldest go, and kiln.log says so. With other flags and a routine:
 *   - SKIP_WORKER beside it wins: the worker does not run at all, and worker_rests says no. Holding again without
 *     SKIP_WORKER goes back to resting, after the 30 updates.
 *   - Holding again without REST_WORKER (a Follow, HoldAt) is that hold alone; with it again, resting starts over.
 *   - A routine that is assigned and not suspended decides for him and the worker runs for it: this hold does not
 *     suspend it (a KEEP_HOME beside it still keeps his home). While the routine is suspended, or once it is removed, the
 *     hold is his again.
 *   - GET_UP, NO_ROAM and KEEP_HOME work as they do without it, whenever the worker runs.
 * The brain has to let go of him in every step worker_rests says no. The hold goes like any other: with its release, its
 * owner's revocation and the world's stop, and from then on his worker runs every update; nothing of it is saved. Needs
 * the sigdb feature KILN_ROUTINES_REST_WORKER_FEATURE (the command list in the worker's context, checked against the
 * game's reflection); without it hold_flags leaves the flag out and the feature's row says why.
 *
 * Getting up (since 0.2.0-dev.32.3; Kiln.Creatures' Follow, Living Legends #48). With KILN_ROUTINES_HOLD_GET_UP a held
 * villager in Sleep is taken out of it the game's own way: at the SleepCheck of the interrupt pass (a player near) the
 * service calls the game's FinishState, so the game's FinishTask follows: its sequence, then the teleport back beside
 * the bed (ActiveNpcStateSaved.teleportPositionAfterFinishing, kept by Sleep before it put him on the bed), then
 * DecideTask, where the hold stands him. A command he takes meanwhile (a GoTo) cuts FinishTask short and leaves him
 * where he is, on the bed: the caller waits while he is in Sleep or FinishTask.
 *
 * No roam (since 0.2.0-dev.32.3; Kiln.Creatures' Follow, Living Legends #50). With KILN_ROUTINES_HOLD_NO_ROAM the game's
 * own roam never takes a held villager: a Roam the game enters by itself (after WaitingCloseToPlayer, after a seat, after
 * its way home: Roam then walks to a random point around his home) becomes the game's Idle, and so does a Roam whose
 * point the walker gave up (a GoTo to a place it has no path to: the walker clears NpcCommon.currentTargetPosition and
 * Roam would pick a point around his home at its next update), at the SleepCheck of the interrupt pass before that
 * update. He stands where his walk ended. A command's Roam (a GoTo he can walk) is unchanged.
 *
 * Keeping the home (since 0.2.0-dev.32.3; Kiln.Creatures' Follow, HoldAt and Stay, Living Legends #51). The game's base
 * adoption (S 0x1f55f0, C 0x458e90; every update with a player near, before the interrupt pass and the state machine)
 * writes a villager's position into his home (ActiveNpcStateSaved.spawnPosition) when he stands more than 150 m from it
 * inside a player base; a vanilla villager never gets that far, one Kiln holds with a wider leash does. With
 * KILN_ROUTINES_HOLD_KEEP_HOME the home he had when the worker's update began is put back on return from base
 * adoption, before every interrupt/state-machine path, through the record's write tracker, so his state machine (its way home) and
 * the bed upkeep never see the moved home. A Reset taken in that update (the summon tool, Villager.Teleport) stays; a home
 * written between updates (Villager.SetHome through kiln.world) is the home of the next update and is kept from then on.
 * A zero home (the game's "none") is not kept. KILN_ROUTINES_HOLD_PASSIVE (with KEEP_HOME only) makes a hold that decides
 * nothing (the game, or his routine, decides; a routine is not suspended by it): Kiln.Creatures' Stay. Releasing a
 * KEEP_HOME hold leaves a tail: the home is kept, the game decides, until an update with a player near leaves the home
 * alone (the game's way home has taken him home, or he left the base); a new hold, the owner's revocation or the world's
 * stop ends it. Both flags need the sigdb feature KILN_ROUTINES_KEEP_HOME_FEATURE (the worker context's
 * base-adoption boundary and ActiveNpcStateSaved record/tracker, routines/ctx.saved and ctx.savedTracker, checked against the game's reflection
 * and, at each update, against the record kiln.world names): without it hold_flags leaves them out and its row says why;
 * an update whose context record is not that one turns them off for the session (row reason "faulted").
 *
 * Travel (since 1.0; capabilities routines.anchors and routines.jobs, travel_flags says which serve). A window's task may
 * be {"kind":"goTo","place":"<local name>","radiusMm":N,"heightMm":N} or {"kind":"job","station":"<local name>",
 * "radiusMm":N,"heightMm":N,"workMinutes":N} (every member once, any order; radiusMm and heightMm 1..2147483647,
 * workMinutes 0..2147483647; never a fallback). In the canonical document such a task's members are in byte order too:
 * {"heightMm":…,"kind":"goTo","place":…,"radiusMm":…} and {"heightMm":…,"kind":"job","radiusMm":…,"station":…,
 * "workMinutes":…}; the other kinds' documents and hashes are unchanged. The place a name stands for is the owner's to
 * set, per villager (set_place: a position, or none with why); Kiln.Blocks resolves its places and its stations'
 * reserved slots into places. At a decision in such a window the villager walks to the place the way the game's GoTo
 * command walks (no command: a Reset or GoTo he takes meanwhile is still a manual one and suspends the routine), or
 * stands when Pre saw him there; a place that is not set refuses the task with its why ("PlaceMissing" when none was
 * given) and the fallback runs once, as for any refused task. A Roam the game enters by itself during the walk (after a
 * player's talk, after its way home) gets the place's point again; a place that moved is aimed at again; a point the
 * game's walker gives up ends the walk where he stands. The arrival is judged at Pre from the server's own position of
 * the villager, never from the walk: within radiusMm across and heightMm up or down of the place, with no teleport (his
 * TeleportCount) since the last look. A goTo then completes ("Completed") and he stays: at the game's next decisions
 * in that window he stands there again under that one invocation, and walks back (a new one) when he is no longer
 * there. A job goes "Working" and stays so, through the game's idle cycles in the same window, until its owner settles
 * it (settle_job: "Completed", or "Refused" with the why) or something ends it. A walk that ended elsewhere is "Refused"
 * ("ShortOfPlace"; "OtherFloor" when he stands within radiusMm across but not heightMm up or down; "Unreachable" when
 * the game's walker gave the point up). A teleport (the engine's, his TeleportCount) is never an arrival: one that left
 * him nearer his home (ActiveNpcStateSaved.spawnPosition) than it moved him is the game's way home or its unstuck
 * step's home or bed, "Refused" ("HomeReturn": the fallback once, the window again after; the way home comes again for
 * a place beyond his leash unless the owner widens it); any other "Suspended" ("Teleported"). A villager that left the
 * world is "Suspended" ("Unloaded"); a job worker no longer at his place "Suspended" ("LeftPlace"); a place withdrawn
 * meanwhile "Suspended" with its why at his next update, which also ends a walk to it where he stands; the window's
 * end, a command, a hold or water as for any task. Nothing is ever completed by a timeout or a teleport, and nothing
 * teleports him. A travel task keeps him awake like any task of the plan but Sleep. Places go with their owner's
 * revocation and with the world's stop.
 *
 * Threads: assign, remove, resume, inspect, subscribe_events, unsubscribe_events, hold, release and worker_rests on the
 * tick thread (KILN_ERR_WRONG_THREAD otherwise); revoke_owner on any thread (it takes effect at the next Pre).
 * The table grows at its end only; check header.size before a member added later.
 */
#ifndef KILN_ROUTINES_H
#define KILN_ROUTINES_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_ROUTINES_SERVICE "kiln.routines"
#define KILN_ROUTINES_VERSION 1u

#define KILN_ROUTINES_FEATURE "routines.decisions"
#define KILN_ROUTINES_MAX_WINDOWS 64u
#define KILN_ROUTINES_MAX_QUEUED 256u
#define KILN_ROUTINES_MAX_PLAN_BYTES 16384u
#define KILN_ROUTINES_MAX_HOLDS 4096u /* since 0.2.0-dev.31.33 */

/* hold flags (since 0.2.0-dev.31.33; hold_flags says which this kiln.routines takes) */
#define KILN_ROUTINES_HOLD_SKIP_WORKER 1u /* the game's villager worker does not run for him (see "A hold that skips") */
#define KILN_ROUTINES_HOLD_GET_UP 2u      /* since 0.2.0-dev.32.3: asleep, he gets up the game's own way (see "Getting up") */
#define KILN_ROUTINES_HOLD_NO_ROAM 4u     /* since 0.2.0-dev.32.3: the game's own roam never takes him (see "No roam") */
#define KILN_ROUTINES_HOLD_KEEP_HOME 8u   /* since 0.2.0-dev.32.3: the game's base adoption never moves his home (see "Keeping the home") */
#define KILN_ROUTINES_HOLD_PASSIVE 16u    /* since 0.2.0-dev.32.3: the hold decides nothing; with KEEP_HOME only (see "Keeping the home") */
#define KILN_ROUTINES_HOLD_REST_WORKER 32u /* since 1.0: the worker rests while nothing asks for it (see "A hold that rests") */
#define KILN_ROUTINES_REST_WORKER_FEATURE "routines.rest_worker" /* since 1.0: the sigdb feature REST_WORKER needs */
#define KILN_ROUTINES_KEEP_HOME_FEATURE "routines.keep_home" /* since 0.2.0-dev.32.3: the sigdb feature KEEP_HOME needs */

/* KilnRoutineResult.reason_code */
enum {
    KILN_ROUTINE_OK = 0,
    KILN_ROUTINE_OWNED_BY = 1,      /* "OwnedBy:<mod>" */
    KILN_ROUTINE_WORLD_STOPPED = 2, /* "WorldStopped" */
    KILN_ROUTINE_REVOKED = 3,       /* "Revoked" */
    KILN_ROUTINE_NOT_ASSIGNED = 4,  /* "NotAssigned": resume of a villager without a routine */
};

/* since 1.0: KilnRoutinePlace.why and settle_job's why: why there is no place now, or why a job failed */
enum {
    KILN_ROUTINE_WHY_NONE = 0,             /* a place: `position` is it; settle_job: the job is done */
    KILN_ROUTINE_WHY_PLACE_MISSING = 1,    /* "PlaceMissing": nothing is set under that name for him */
    KILN_ROUTINE_WHY_TARGET_GONE = 2,      /* "TargetGone": the place followed an entity that is not in the world */
    KILN_ROUTINE_WHY_STATION_BUSY = 3,     /* "StationBusy": every slot of the station is reserved */
    KILN_ROUTINE_WHY_NO_INGREDIENTS = 4,   /* "NoIngredients": the job's inputs are not there */
    KILN_ROUTINE_WHY_NO_OUTPUT_SPACE = 5,  /* "NoOutputSpace": the job's output has no room */
    KILN_ROUTINE_WHY_JOB_FAILED = 6,       /* "JobFailed": the job's result failed */
};

/* since 1.0: travel_flags */
#define KILN_ROUTINES_TRAVEL_GOTO 1u /* goTo tasks serve (routines.anchors) */
#define KILN_ROUTINES_TRAVEL_JOB 2u  /* job tasks serve (routines.jobs) */

/* since 1.0: a place for set_place */
typedef struct KilnRoutinePlace {
    uint32_t size;        /* sizeof(KilnRoutinePlace) */
    uint32_t why;         /* KILN_ROUTINE_WHY_NONE: `position` is the place; else there is none now, and why */
    float position[3];    /* server world metres, where his feet are to stand; finite and not (0, 0, 0) (the game's "no point") */
    uint32_t reserved;    /* 0 */
} KilnRoutinePlace;

/* restore's flags */
#define KILN_ROUTINE_RESTORE_SUSPENDED 1u /* the saved assignment was suspended by a manual command */

typedef struct KilnRoutineResult {
    uint32_t size; /* sizeof(KilnRoutineResult) of the service */
    uint32_t ok;
    uint64_t ticket;
    uint64_t revision; /* the assignment's revision after the change; 0 when it has none */
    uint32_t npc_id;
    uint32_t reason_code; /* KILN_ROUTINE_* */
    KilnStr reason;       /* callback lifetime; empty when ok */
} KilnRoutineResult;

typedef void(KILN_CALL* KilnRoutineDone)(const KilnRoutineResult* result, void* user);
typedef void(KILN_CALL* KilnRoutineEventFn)(KilnStr json, void* user);

typedef struct KilnRoutinesApi {
    KilnServiceHeader header; /* { sizeof(KilnRoutinesApi), KILN_ROUTINES_VERSION } */

    /* Queues "bind this plan to the villager". KILN_ERR_INVALID_ARGUMENT: npc_id 0, no `done`, a plan that is not a
     * sound format-1 document, or a plan of another mod than the owner's; KILN_ERR_BUFFER_TOO_SMALL: the queue is
     * full; KILN_ERR_UNAVAILABLE: routines.decisions is off or held, or no server world runs. */
    KilnResult(KILN_CALL* assign)(KilnOwner owner, uint32_t npc_id, KilnStr plan_json, KilnRoutineDone done,
                                  void* user, uint64_t* ticket);
    /* Queues "take the routine off the villager". No routine: ok = 1, revision 0, no event. */
    KilnResult(KILN_CALL* remove)(KilnOwner owner, uint32_t npc_id, KilnRoutineDone done, void* user,
                                  uint64_t* ticket);
    /* Queues "end the manual suspension". Not suspended: ok = 1, the old revision, no event. */
    KilnResult(KILN_CALL* resume)(KilnOwner owner, uint32_t npc_id, KilnRoutineDone done, void* user,
                                  uint64_t* ticket);
    /* The villager's snapshot as JSON (not NUL-terminated). KILN_ERR_NOT_FOUND: no routine. *out_len = the length;
     * KILN_ERR_BUFFER_TOO_SMALL when it is more than cap (nothing is written). */
    KilnResult(KILN_CALL* inspect)(uint32_t npc_id, char* json, size_t cap, size_t* out_len);
    /* The owner is going (its mod unloads): at the next Pre its queued changes are dropped without a call and its
     * assignments are removed (reason "OwnerUnloaded"), each with its event. Any thread. */
    void(KILN_CALL* revoke_owner)(KilnOwner owner);

    /* Framework only (Kiln.Blocks): the events above. At most 8 subscribers (KILN_ERR_UNAVAILABLE beyond). The
     * subscription goes with `owner`, or with unsubscribe_events. */
    KilnResult(KILN_CALL* subscribe_events)(KilnOwner owner, KilnRoutineEventFn fn, void* user, KilnHandle* out);
    KilnResult(KILN_CALL* unsubscribe_events)(KilnHandle handle);

    /* ---- framework members (Kiln.Blocks). The service is new in 0.2.0-dev.31 and ships with every member of this
     * table; a reader still checks header.size before using one of these (the test kit's fake serves the seven above). */

    /* Framework only (Kiln.Blocks, when a world is ready after a restart): queues "bind this saved assignment again"
     * at the saved revision, not a new one, with the saved manual suspension (flags). An empty reason: a plain rebind,
     * no event; a reason (e.g. "Migrated", the caller gave a new revision): an assignment event with that reason.
     * Refused with OwnedBy like assign when another mod's routine holds the villager. The world's revision counter is
     * raised to at least the revision. Same threads and errors as assign; revision 0 is KILN_ERR_INVALID_ARGUMENT. */
    KilnResult(KILN_CALL* restore)(KilnOwner owner, uint32_t npc_id, KilnStr plan_json, uint64_t revision, uint32_t flags,
                                   KilnStr reason, KilnRoutineDone done, void* user, uint64_t* ticket);
    /* Framework only: the next revision the world gives is above floor (the highest revision a saved world ever
     * gave, also of assignments since removed). Tick thread; KILN_ERR_UNAVAILABLE when no world runs. */
    KilnResult(KILN_CALL* set_revision_floor)(uint64_t floor);
    /* Framework only: `owner` is the owner mod `mod_id`'s calls come with (see Owners above). Tick thread;
     * KILN_ERR_INVALID_ARGUMENT for owner 0 or an empty or over-long mod id. */
    KilnResult(KILN_CALL* claim_mod)(KilnOwner owner, KilnStr mod_id);

    /* ---- since 0.2.0-dev.31.33: holds (see Holds above). A reader checks header.size before these. ---- */

    /* Holds the villager from the next Pre; holding one that is held already keeps the one hold (the owner becomes
     * `owner`, the flags become `flags`). flags: 0, or any of KILN_ROUTINES_HOLD_SKIP_WORKER (since 0.2.0-dev.31.33)
     * KILN_ROUTINES_HOLD_GET_UP, KILN_ROUTINES_HOLD_NO_ROAM, KILN_ROUTINES_HOLD_KEEP_HOME and KILN_ROUTINES_HOLD_PASSIVE
     * (since 0.2.0-dev.32.3; PASSIVE only with KEEP_HOME) and KILN_ROUTINES_HOLD_REST_WORKER (since 1.0); an older
     * kiln.routines, or one whose routines.keep_home or routines.rest_worker is off, refuses a flag it does not take.
     * Holding a villager whose released hold left a tail ends the tail. KILN_ERR_INVALID_ARGUMENT: owner or npc_id 0, a
     * flag this one does not take;
     * KILN_ERR_BUFFER_TOO_SMALL: KILN_ROUTINES_MAX_HOLDS villagers are held; KILN_ERR_UNAVAILABLE: routines.decisions
     * is off or held, or no server world runs. */
    KilnResult(KILN_CALL* hold)(KilnOwner owner, uint32_t npc_id, uint32_t flags);
    /* Ends the hold from the next Pre: the game decides for the villager again (or its routine, unless it is
     * suspended); a KEEP_HOME hold leaves its tail (see "Keeping the home"). KILN_ERR_NOT_FOUND: not held. Any owner may
     * release. */
    KilnResult(KILN_CALL* release)(KilnOwner owner, uint32_t npc_id);

    /* ---- since 0.2.0-dev.31.33. A reader checks header.size before this. ---- */

    /* The hold flags this kiln.routines takes (KILN_ROUTINES_HOLD_SKIP_WORKER; KILN_ROUTINES_HOLD_GET_UP,
     * KILN_ROUTINES_HOLD_NO_ROAM, and with routines.keep_home KILN_ROUTINES_HOLD_KEEP_HOME and KILN_ROUTINES_HOLD_PASSIVE,
     * since 0.2.0-dev.32.3; with routines.rest_worker KILN_ROUTINES_HOLD_REST_WORKER, since 1.0); 0 while
     * routines.decisions is off. Any thread. */
    uint32_t(KILN_CALL* hold_flags)(void);

    /* ---- since 1.0: travel and jobs (see Travel above). A reader checks header.size before these. ---- */

    /* Sets the place `name` stands for, for the villager, in the owner's mod's plans: a position (place->why 0), none now
     * with why (place->why a KILN_ROUTINE_WHY_*), or gone (place null: the task refuses with "PlaceMissing"). From the next
     * Pre; a position that moved makes a walk under way aim again. KILN_ERR_INVALID_ARGUMENT: owner, npc_id or name
     * missing, an owner no mod is bound to (claim_mod, or an assign, first), a name that is not local, a size too small,
     * a position that is not finite or is (0, 0, 0), an unknown why; KILN_ERR_UNAVAILABLE: travel is off or no server
     * world runs. Tick thread. */
    KilnResult(KILN_CALL* set_place)(KilnOwner owner, uint32_t npc_id, KilnStr name, const KilnRoutinePlace* place);
    /* Settles the job the villager works now (the invocation of its task events): why KILN_ROUTINE_WHY_NONE done (the
     * task "Completed"), another why failed ("Refused" with it), at the next Pre. Once per invocation: a second settle
     * of it, or a settle of a job that is not at work now (it ended, or never was), is KILN_ERR_NOT_FOUND; a job that
     * ends before that Pre (a command, the window's end) keeps how it ended and the settle is dropped.
     * KILN_ERR_INVALID_ARGUMENT: owner or npc_id 0, another owner's routine, an unknown why; KILN_ERR_UNAVAILABLE:
     * travel is off or no server world runs. Tick thread. */
    KilnResult(KILN_CALL* settle_job)(KilnOwner owner, uint32_t npc_id, uint64_t invocation, uint32_t why);
    /* KILN_ROUTINES_TRAVEL_GOTO and KILN_ROUTINES_TRAVEL_JOB when they serve here (routines.decisions on, the walk's target
     * and the villager's TeleportCount resolved); 0 otherwise. Any thread. */
    uint32_t(KILN_CALL* travel_flags)(void);

    /* ---- since 1.0. A reader checks header.size before this. ---- */

    /* Whether a villager held with KILN_ROUTINES_HOLD_REST_WORKER is at rest: KILN_OK when nothing wanted anything of his
     * worker in the last step (it rested in it; or the game did not call it, because a control lease has his SteeringAgent,
     * and since it rested he stood in Idle with no talk and no command) and nothing this service took since changes that (a
     * hold without the flag, an assign, a restore or a resume queued for him, an owner that is going); KILN_ERR_NOT_FOUND
     * otherwise, also for a villager who is not held, is held with SKIP_WORKER, or left the world. Driving him with a lease
     * does not end it by itself. The answer is about the step that ended: it holds on the tick thread until the next step's
     * jobs run, so ask in every step before you act on him, and never keep it. A command sent to him since that step is not
     * in it (it is met in the next step): who sent one waits a step. Tick thread
     * (KILN_ERR_WRONG_THREAD); KILN_ERR_INVALID_ARGUMENT: npc_id 0. */
    KilnResult(KILN_CALL* worker_rests)(uint32_t npc_id);
} KilnRoutinesApi;

#if defined(__cplusplus) && (defined(_WIN64) || defined(__x86_64__) || defined(__aarch64__))
static_assert(sizeof(KilnRoutineResult) == 48, "KilnRoutineResult");
static_assert(offsetof(KilnRoutinesApi, assign) == sizeof(KilnServiceHeader), "kiln.routines v1 starts after the header");
static_assert(offsetof(KilnRoutinesApi, unsubscribe_events) == sizeof(KilnServiceHeader) + 6 * sizeof(void*), "kiln.routines");
static_assert(offsetof(KilnRoutinesApi, restore) == sizeof(KilnServiceHeader) + 7 * sizeof(void*), "kiln.routines framework members");
static_assert(offsetof(KilnRoutinesApi, claim_mod) == sizeof(KilnServiceHeader) + 9 * sizeof(void*), "kiln.routines framework members");
static_assert(offsetof(KilnRoutinesApi, hold) == sizeof(KilnServiceHeader) + 10 * sizeof(void*), "kiln.routines holds (0.2.0-dev.31.33)");
static_assert(offsetof(KilnRoutinesApi, hold_flags) == sizeof(KilnServiceHeader) + 12 * sizeof(void*), "kiln.routines (0.2.0-dev.31.33)");
static_assert(offsetof(KilnRoutinesApi, set_place) == sizeof(KilnServiceHeader) + 13 * sizeof(void*), "kiln.routines travel (1.0)");
static_assert(sizeof(KilnRoutinePlace) == 24, "KilnRoutinePlace");
static_assert(offsetof(KilnRoutinesApi, worker_rests) == sizeof(KilnServiceHeader) + 16 * sizeof(void*), "kiln.routines (1.0)");
static_assert(sizeof(KilnRoutinesApi) == sizeof(KilnServiceHeader) + 17 * sizeof(void*), "kiln.routines");
#endif

#ifdef __cplusplus
}
#endif
#endif /* KILN_ROUTINES_H */
