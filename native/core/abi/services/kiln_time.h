/* SPDX-License-Identifier: MIT
 * kiln.time v2: time of day on the server world (g38_daytime::Daytime), a weather re-roll (WeatherSystem), and (v2, since
 * 0.2.0-dev.27) the weather table, each layer's current phenomenon and choosing one.
 *
 * The server owns the day/night clock: a change made here is replicated to every client by the game itself (the
 * GameServer's ServerInfo message carries the Daytime anchor whenever its change counter moves) and is saved with the
 * world (the savegame stores the time of day; loading restores it through the game's setTimeOfDay).
 * See docs/re/time.md for the evidence and docs/kiln/services/time.md for usage. */
#ifndef KILN_TIME_H
#define KILN_TIME_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_TIME_SERVICE "kiln.time"
#define KILN_TIME_VERSION 7u  /* v2 (0.2.0-dev.27): weather_table, weather_layers, weather_set, weather_room, weather_change_seq,
                                 weather_changes; v3 (0.2.0-dev.32): set_time_of_day_by, set_time_scale_by; v4
                                 (0.2.0-dev.32.12): client_get; v5 (1.0): a hold for each owner; v6 (1.0): client_weather; v7 (1.0): local time; check header.size */

/* set_time_of_day modes */
enum {
    /* Default. Jump forward to the next time the clock shows `hours` (today if still ahead, else tomorrow). The game
     * clock stays monotonic, so weather and anything else timed on it keeps running. */
    KILN_TIME_SET_FORWARD = 0,
    /* Call the game's own setTimeOfDay (what the in-game admin menu and savegame load do): the game clock restarts at
     * day 0. Weather timed on the old clock may then wait for a long while; follow with reset_weather. */
    KILN_TIME_SET_GAME = 1,
};

typedef struct KilnTimeState {
    uint32_t size;               /* sizeof(KilnTimeState) of the service that filled it */
    uint8_t is_day;              /* day phase (day_start <= time < night_start), as of the last sim step */
    uint8_t weather_available;   /* reset_weather can work (the server WeatherSystem was seen) */
    uint8_t weather_choice_ready;/* v2: weather_set would take a request now (feature time.weather_choose, not switched
                                    off, and the server's weather has updated in this world); any thread, as get */
    uint8_t reserved;
    double hours;                /* time of day 0..24 at the current game clock (exact; reflects a set at once) */
    double hours_field;          /* the Daytime time-of-day field, written by the game once per sim step */
    double day_start_hours;      /* start of the day phase (6.0 by default) */
    double night_start_hours;    /* start of the night phase (18.0 by default) */
    double day_length_s;         /* real seconds the day phase lasts (GameSettings.dayTimeDuration) */
    double night_length_s;       /* real seconds the night phase lasts (GameSettings.nightTimeDuration) */
    float time_scale;            /* 1.0; raised by the game while players sleep at night */
    uint32_t change_counter;     /* +1 on every re-anchor; the server re-sends the time to clients when it moves */
    int64_t ecs_time_ns;         /* the world's ECS time now (clock period x clock) */
    int64_t game_time_ns;        /* the day/night cycle clock now (game time; one cycle = day + night length) */
    int64_t anchor_ecs_ns;       /* Daytime anchor: ECS time ... */
    int64_t anchor_game_ns;      /* ... and game time at the last re-anchor */
    uint32_t synced_counter;     /* change counter the server last put into a ServerInfo message; UINT32_MAX = unknown */
    uint32_t weather_layers;     /* weather layer count (0 = unknown) */
} KilnTimeState;

/* ---------------------------------------------------------------------------------------------- weather ------ */

/* since 0.2.0-dev.27 (feature time.weather_choose; KILN_ERR_UNAVAILABLE without it, and until the server's weather has
 * run once after the world started).
 *
 * The weather is the game's WeatherSystem: a few layers (9 on 26430253), each running one phenomenon at a time from its
 * range of the game's WeatherSystemResource (clouds over the whole world in layer 0, rain or snowy rain over one region
 * in each of the others, "nothing" in between). When a layer's time is up the game rolls the next phenomenon by the
 * table's weights and its duration between the phenomenon's min and max (game time: the day/night clock, so a faster
 * clock speeds the weather too). Choosing one calls the game's own start of a phenomenon for that layer, the way the
 * game's own weather state configurations do (SetPhenomenon): the layer's instances end, the chosen one starts with the
 * game's random position, size and drift inside the layer's region, and the game replicates it to every client.
 *
 * Persistence: none. After a restart the layers run what the game rolls anew (lab: a two-hour phenomenon left before an
 * autosave was gone after the load; the load also restarts the game clock in its first cycle). A hold
 * (KILN_TIME_WEATHER_HOLD) is Kiln's and ends with the process.
 *
 * Holds have an owner (since 1.0, of the clock's speed and of each weather layer): one hold per owner; the newest wins,
 * and when it ends (released, or its owner revoked: a mod unloading) the one beneath comes back. A release ends only the
 * caller's own (weather_set's owner, set_time_scale_by's; set_time_scale's and a weather_set of owner 0 count as one
 * owner 0); release_time_scales and KILN_TIME_WEATHER_EVERYONE end everyone's. A timed weather choice replaces the
 * caller's own hold alone and runs its time, then another owner's hold takes the layer again. The Gate's holds of
 * worldState lie above all of them. */

/* KilnTimeWeatherRequest.flags */
enum {
    KILN_TIME_WEATHER_HOLD = 0x01u,    /* set: every time the game rolls this layer again, Kiln starts the same choice
                                          (each run lasts the phenomenon's own duration) until a release */
    KILN_TIME_WEATHER_RELEASE = 0x02u, /* hand the layer back: the hold ends; `phenomenon` and `duration_ns` unused */
    KILN_TIME_WEATHER_NOW = 0x04u,     /* with RELEASE: the layer's phenomenon ends and the game rolls a new one in the
                                          same update; without it the running one finishes its time first (nothing ends
                                          now while another owner's hold stays on the layer) */
    KILN_TIME_WEATHER_EVERYONE = 0x08u,/* with RELEASE (since 1.0): every owner's hold on the layer ends, not only the
                                          caller's */
};

#define KILN_TIME_WEATHER_NOTHING (-1) /* KilnTimeWeatherRequest.phenomenon: the layer's own "nothing" */

typedef struct KilnTimeWeatherPhenomenon {
    uint32_t size;            /* sizeof(KilnTimeWeatherPhenomenon) */
    uint16_t index;           /* index in the game's phenomenon table (WeatherSystemResource.phenomenons) */
    uint8_t layer;            /* the layer whose range holds it; 0xFF: no layer rolls it (the game's debug entries) */
    uint8_t effect;           /* keen::WeatherPhenomenonEffect: 0 none, 1 rain, 2 blizzard */
    uint8_t guid[16];
    float probability;        /* its weight in its layer's roll */
    uint32_t flags;           /* keen::WeatherSystemPhenomenonResourceFlags bits */
    int64_t duration_min_ns;  /* game time */
    int64_t duration_max_ns;
    char name[64];            /* the game's debugName ("clouds_few", "rain", ...), UTF-8, NUL-terminated */
} KilnTimeWeatherPhenomenon;

typedef struct KilnTimeWeatherLayer {
    uint32_t size;            /* sizeof(KilnTimeWeatherLayer) */
    uint8_t index;
    uint8_t first;            /* the layer's range in the table: first .. first + count - 1 */
    uint8_t count;
    uint8_t held;             /* 1: Kiln holds a choice on this layer */
    uint8_t restrict_mask;    /* the region mask the layer is limited to (0xFF none) */
    uint8_t exclude_mask;     /* the region mask it avoids (0xFF none) */
    uint8_t reserved[2];
    uint8_t guid[16];
    float nothing_probability;/* the weight of "nothing" in its roll */
    int32_t current;          /* the phenomenon running: a table index, KILN_TIME_WEATHER_NOTHING, or -2 (none yet) */
    int32_t held_phenomenon;  /* the held choice (table index or NOTHING); -2 when not held */
    uint32_t instance;        /* the running instance's handle (0: none, e.g. "nothing") */
    uint32_t kiln_changes;    /* +1 each time Kiln started or ended something on this layer */
    uint32_t reserved2;
    int64_t next_ns;          /* game time of the layer's next roll */
    int64_t now_ns;           /* the weather clock at the last weather update */
} KilnTimeWeatherLayer;

typedef struct KilnTimeWeatherRequest {
    uint32_t size;            /* sizeof(KilnTimeWeatherRequest) */
    uint32_t flags;           /* KILN_TIME_WEATHER_* */
    uint32_t layer;
    int32_t phenomenon;       /* a table index inside the layer's range, or KILN_TIME_WEATHER_NOTHING */
    int64_t duration_ns;      /* 0: the phenomenon's own duration (rolled by the game); > 0: the layer is rolled again
                                 this long after the start (game time; its fade-out follows): Kiln passes it plus the
                                 phenomenon's despawn fade as the override the game's own state configurations use */
} KilnTimeWeatherRequest;

/* KilnTimeWeatherResult.status */
enum {
    KILN_TIME_WEATHER_DONE = 0,        /* the game started it (or released it); `current` says what runs now */
    KILN_TIME_WEATHER_DROPPED = 1,     /* not run: the server world closed, or its weather did not update for 10 s */
    KILN_TIME_WEATHER_FAILED = 2,      /* the game's call faulted (choice is then off until a restart) */
};

typedef struct KilnTimeWeatherResult {
    uint32_t size;
    int32_t status;           /* KILN_TIME_WEATHER_* status */
    uint64_t ticket;
    uint32_t layer;
    uint32_t flags;           /* the request's */
    int32_t current;          /* as KilnTimeWeatherLayer.current, right after */
    uint32_t instance;
    int64_t next_ns;          /* the layer's next roll (game time) */
    int64_t now_ns;           /* the weather clock when it ran */
    char message[128];        /* why, for anything but DONE */
} KilnTimeWeatherResult;

/* Tick thread, Pre of the step after the weather update that ran it. */
typedef void(KILN_CALL* KilnTimeWeatherDoneFn)(const KilnTimeWeatherResult* result, void* user);

/* One change of what a layer runs, in the order it happened: a phenomenon started (by Kiln's choice, a held roll, or the
 * game's own roll or state), a restart of the same phenomenon (another instance), or a layer emptied. Kiln records them
 * where they happen: before, between and after Kiln's requests and the game's roll in each weather update. A release
 * that has the game roll now, and reset_weather, are recorded as the game's roll they cause, marked by_kiln. */
typedef struct KilnTimeWeatherChange {
    uint32_t size;            /* sizeof(KilnTimeWeatherChange) */
    uint8_t layer;
    uint8_t by_kiln;          /* 1: Kiln's choice, held roll, release now or reset caused it; 0: the game's own */
    uint8_t held;             /* 1: Kiln holds the layer right after it */
    uint8_t reserved;
    uint64_t seq;             /* 1, 2, ... in the order the changes happened (all layers) */
    int32_t before;           /* as KilnTimeWeatherLayer.current, before the change */
    int32_t after;            /* ... and right after it */
    uint32_t instance_before; /* the instances (equal phenomena with other instances: a restart) */
    uint32_t instance_after;
    int64_t now_ns;           /* the weather clock when it happened */
} KilnTimeWeatherChange;

/* ---------------------------------------------------------------------------------- the client's clock (v4) ---- */

/* since 0.2.0-dev.32.12 (client_get). The game client's own day/night clock: the client world's g38_daytime::Daytime,
 * which the client's program client_update_daytime advances every client step from the anchor the server sends
 * (ServerInfo's daytimeSync) and the HUD's player_daytime_ui reads. A joined client has it for any server, a vanilla
 * one too; a hosted game's client world has its own copy of the host's clock. Read-only: the server owns the clock
 * (get/set_time_of_day), a client cannot change it. Copied at the end of every client-world step on the game's main
 * thread; client_get answers from that copy on any thread. */
typedef struct KilnTimeClientState {
    uint32_t size;               /* in: sizeof(KilnTimeClientState) the caller knows (v4's at least); out: what was filled */
    uint8_t is_day;              /* the client clock's day phase flag, as of its last step */
    uint8_t game_client;         /* 1: this process is a game client (its client worlds have the clock); 0: a dedicated
                                    server, which never has one (read get there) */
    uint8_t reserved[2];
    double hours;                /* time of day 0..24, the client clock's time-of-day field (what the HUD shows) */
    double day_start_hours;      /* start of the day phase (6.0 by default) */
    double night_start_hours;    /* start of the night phase (18.0 by default) */
    double day_length_s;         /* real seconds the day phase lasts (the server's GameSettings.dayTimeDuration) */
    double night_length_s;       /* real seconds the night phase lasts */
    float time_scale;            /* 1.0; raised while the server's players sleep (it follows the server's sync) */
    uint32_t change_counter;     /* the client copy's change counter */
    uint64_t step;               /* the client-world step at whose end it was read */
    char detail[96];             /* why there is no clock (KILN_ERR_UNAVAILABLE), NUL-terminated; "" with one */
} KilnTimeClientState;

/* v6: what the game's client shows at the local player (client_weather): the game's own weather sample (rain, snow,
 * blizzard and the rest, clear) of the client's weather system at the player's position, taken a few times a second.
 * Fog and clouds are not part of the game's sample. */
typedef struct KilnTimeClientWeather {
    uint32_t size;       /* in: sizeof(KilnTimeClientWeather) the caller knows; out: what was filled */
    uint32_t revision;   /* goes up when the strongest of the four changes, one moves by 0.01 or more, or the read
                            starts or stops; 0 before the first read of the process */
    float clear;         /* the four are shares of 0..1 and add up to 1 */
    float rain;
    float snow;
    float blizzard;
    uint8_t game_client; /* 1: this process is a game client; 0: a dedicated server, which never has a local player */
    uint8_t look_only;   /* in: 1 asks how it stands without using it (a status row): it starts no sampling */
    uint8_t reserved[2];
    char detail[96];     /* why there is no read (KILN_ERR_UNAVAILABLE), NUL-terminated; "" with one */
} KilnTimeClientWeather;

/* Local projection of the clock on a game client, since 1.0. true_hours follows the server sync.
 * shown_hours is the HUD clock at client Post. holder == 0 means no hold, including during catch-up. */
typedef struct KilnTimeLocalState {
    uint32_t size, catching_up;
    double shown_hours, true_hours, wanted_hours;
    KilnOwner holder;
    KilnHandle lease;
} KilnTimeLocalState;

typedef struct KilnTimeApi {
    KilnServiceHeader header; /* { sizeof(KilnTimeApi), KILN_TIME_VERSION } */
    /* Current state. Any thread (reads only). KILN_ERR_UNAVAILABLE until the world has been created. */
    KilnResult(KILN_CALL* get)(KilnTimeState* out);
    /* Sets the time of day (hours, wrapped into 0..24). Tick thread only (Pre or Post). mode: KILN_TIME_SET_*. */
    KilnResult(KILN_CALL* set_time_of_day)(double hours, uint32_t mode);
    /* Ends every weather phenomenon and makes each weather layer pick a new one on the server's next weather update
     * (same frame). Clients are told through the game's own weather sync. Tick thread only. */
    KilnResult(KILN_CALL* reset_weather)(void);
    /* Later additions: check header.size before calling. */
    /* Holds the day/night clock's speed: scale 0 stops the clock, 1 is the game's normal speed, more runs it faster
     * (at most 1000). While held, the game's own speed changes (sleeping) are refused. A negative scale ends the caller's
     * own hold (since 1.0; the newest other one comes back, or the game decides again). Session state: it ends when the
     * world closes, and an owner's ends with the owner. Clients follow through the game's own
     * daytime sync. Tick thread only. KILN_ERR_UNAVAILABLE when this build has no feature time.scale. */
    KilnResult(KILN_CALL* set_time_scale)(float scale);
    /* The speed Kiln holds; -1 when the game decides; -2 when this build cannot hold it. Any thread. */
    float(KILN_CALL* time_scale_hold)(void);

    /* ---- v2, since 0.2.0-dev.27: choosing the weather (see "weather"; check header.size) ---- */

    /* The game's phenomenon table, `capacity` records of `item_size` bytes (at least the v2 size; the stride).
     * *out_count = the table's size (more than capacity: the first `capacity` are written and KILN_ERR_BUFFER_TOO_SMALL
     * is returned). Tick thread. */
    KilnResult(KILN_CALL* weather_table)(KilnTimeWeatherPhenomenon* out, uint32_t capacity, uint32_t item_size,
                                         uint32_t* out_count);
    /* Every layer's state, as weather_table writes records. Tick thread. */
    KilnResult(KILN_CALL* weather_layers)(KilnTimeWeatherLayer* out, uint32_t capacity, uint32_t item_size,
                                          uint32_t* out_count);
    /* Queues a choice or a release for one layer; it runs in the server's next weather update (the same frame, after the
     * sim step) and `done` (optional) runs in the next Pre. KILN_ERR_INVALID_ARGUMENT: a layer or phenomenon outside
     * the table (a phenomenon must lie in the layer's range), a negative duration, unknown flags; KILN_ERR_UNAVAILABLE:
     * no feature time.weather_choose, or the weather has not run yet; KILN_ERR_WRONG_THREAD off the tick thread;
     * KILN_ERR_BUFFER_TOO_SMALL: 256 requests are waiting (a refusal for now; nothing was queued). A request for several
     * layers checks weather_room first: only the tick thread adds to the queue, so the room it saw is still there. */
    KilnResult(KILN_CALL* weather_set)(KilnOwner owner, const KilnTimeWeatherRequest* request, KilnTimeWeatherDoneFn done,
                                       void* user, uint64_t* out_ticket);
    /* How many more requests weather_set takes now (0..256). Any thread. */
    uint32_t(KILN_CALL* weather_room)(void);
    /* The seq of the newest KilnTimeWeatherChange (0: none yet). Any thread. */
    uint64_t(KILN_CALL* weather_change_seq)(void);
    /* The changes after `after_seq`, oldest first, `capacity` records of `item_size` bytes (at least
     * sizeof(KilnTimeWeatherChange)). *out_count = how many there are (more than capacity: the first `capacity` are
     * written, KILN_ERR_BUFFER_TOO_SMALL). The newest 512 are kept: a reader that falls further behind sees a gap in seq.
     * Any thread. */
    KilnResult(KILN_CALL* weather_changes)(uint64_t after_seq, KilnTimeWeatherChange* out, uint32_t capacity,
                                           uint32_t item_size, uint32_t* out_count);

    /* ---- v3, since 0.2.0-dev.32 (the Gate): the setters with the caller's owner (check header.size) ---- */

    /* set_time_of_day and set_time_scale as before (the same write at once, the same rules), and the Gate's journal of
     * worldState.timeOfDay / timeScale names `owner` (docs/kiln/services/worldstate.md): Conflicts shows who set them,
     * and when the owner's mod is removed its time of day comes back off if the field still holds it (its speed is a
     * hold, see v5: the one beneath comes back). The v1 members are
     * journaled under kiln.time itself. KILN_ERR_INVALID_ARGUMENT for owner 0. weather_set already takes its owner. */
    KilnResult(KILN_CALL* set_time_of_day_by)(KilnOwner owner, double hours, uint32_t mode);
    KilnResult(KILN_CALL* set_time_scale_by)(KilnOwner owner, float scale);

    /* ---- v4, since 0.2.0-dev.32.12: the game client's own clock (see "the client's clock"; check header.size) ---- */

    /* The client world's clock as of the end of its last step with a good read (out->step; a step whose read was not a
     * clock keeps the one before it). Any thread. Set out->size first. KILN_OK: out holds the clock.
     * KILN_ERR_UNAVAILABLE: no clock of this client world yet, out->detail says why (not a game client; no client world:
     * the main menu, loading; the clock holds no day phase yet; the client world has no Daytime; world.lifecycle is
     * unavailable). game_client still reports the process side; the clock fields are zero. Starting or leaving a client
     * world clears the copy. KILN_ERR_INVALID_ARGUMENT: out is null or out->size is smaller than v4's. */
    KilnResult(KILN_CALL* client_get)(KilnTimeClientState* out);

    /* ---- v5, since 1.0: a hold for each owner (see "Holds have an owner"; check header.size) ---- */

    /* The owner the held speed comes from: the newest hold's, or the Gate pin's over it. *out_owner = 0 when nothing is
     * held, or the holder named none. Any thread. KILN_ERR_UNAVAILABLE when this build cannot hold the speed. */
    KilnResult(KILN_CALL* time_scale_holder)(KilnOwner* out_owner);
    /* What `owner` holds itself: its speed, -1 when it holds none, -2 when this build cannot hold it. Any thread. */
    float(KILN_CALL* time_scale_held_by)(KilnOwner owner);
    /* Ends every owner's speed hold, for admin tools (`owner`: who asked, for the Gate's journal). A Gate pin stays.
     * Tick thread; errors as set_time_scale. */
    KilnResult(KILN_CALL* release_time_scales)(KilnOwner owner);
    /* A weather layer's hold: *out_holder = the owner it comes from (0: none held, or the holder named none),
     * *out_own = what `owner` holds there itself (a table index, KILN_TIME_WEATHER_NOTHING, or -2: nothing). Any thread.
     * KILN_ERR_INVALID_ARGUMENT: a layer past the limit, or a null pointer. */
    KilnResult(KILN_CALL* weather_holder)(uint32_t layer, KilnOwner owner, KilnOwner* out_holder, int32_t* out_own);
    /* Who made the weather change `seq` (KilnTimeWeatherChange.seq): the owner of the choice, of the hold a held roll
     * follows, or of the release with now or the reset that had the game roll. *out_owner = 0 for the game's own roll
     * (by_kiln 0) and for a caller that named none. Any thread. KILN_ERR_NOT_FOUND: no such change among the newest 512.
     * KILN_ERR_INVALID_ARGUMENT: a null pointer. */
    KilnResult(KILN_CALL* weather_change_owner)(uint64_t seq, KilnOwner* out_owner);
    /* reset_weather naming its caller, so that the changes its rolls make name it. Errors as reset_weather. */
    KilnResult(KILN_CALL* reset_weather_by)(KilnOwner owner);

    /* ---- v6, since 1.0: the local player's weather on a game client (check header.size) ---- */

    /* The last sample (at most a few tenths of a second old). Any thread; reads only. Set out->size first, the rest zero.
     * Works on a client that joined a server, a vanilla one too, and on a host. Kiln samples only for who uses it: from the
     * first call without look_only on (Kiln.Host makes it at the start for a C# mod that uses ClientWeather), so call it
     * once at your start; the first sample is there a client step or two later. KILN_ERR_UNAVAILABLE: none now, out->detail
     * says why (not a game client; no client world; no local player yet; nobody uses it yet; this game build lacks feature
     * weather.sample or time.weather). out->revision and out->game_client are set then too, the weights are zero.
     * KILN_ERR_INVALID_ARGUMENT: out is null or out->size is too small. */
    KilnResult(KILN_CALL* client_weather)(KilnTimeClientWeather* out);

    /* v7, since 1.0. Client only, any thread. No server write. One request per owner, newest wins.
     * Set hours in [0,24). The returned lease releases only this revision. Retirement or world stop
     * ends it too. On the last release the displayed clock moves forward to the server's time.
     * get_local takes out->size. UNAVAILABLE before a good client step or on a dedicated server. */
    KilnResult(KILN_CALL* set_local)(KilnOwner owner, double hours, KilnHandle* lease);
    KilnResult(KILN_CALL* clear_local)(KilnOwner owner, KilnHandle lease);
    KilnResult(KILN_CALL* get_local)(KilnTimeLocalState* out);
} KilnTimeApi;

#ifdef __cplusplus
}
#endif
#endif
