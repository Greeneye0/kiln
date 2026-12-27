/* SPDX-License-Identifier: MIT
 * kiln.audio v1: play sounds, music and voice-over in the game client (docs/kiln/services/audio.md, research
 * docs/re/audio.md). Client only: the dedicated server has no sound system, and the service is absent there.
 *
 * What it drives: Keen's own sound system. A sound is a SoundContainerResource GUID (a "cue": takes, volume, loop,
 * 3D distances, voice limits), vanilla or served by kiln.assets, started in one of the game's sound scenes. Voice-over
 * lines are VoiceoverResource GUIDs (one cue per voice language) played through the game's voice-over manager: the
 * dialogue channel (one line at a time, at a speaker, the voice-over volume setting) or the lore queue (narration:
 * LoreVoiceover scene, ducks music and game sounds, the player's auto-play setting).
 *
 * Threads
 *  - Every function may be called from any thread. Requests are queued and executed on the game's main thread: sound
 *    calls in the next UI frame (menus included, needs kiln.ui) or the next client-world step, whichever comes first;
 *    voice-over calls inside the game's voice-over update (in game only). A handle is returned at once in state
 *    PENDING.
 *  - state / info / status / volume read Kiln's own bookkeeping (updated every frame on the main thread), never game memory.
 * Handles
 *  - KilnSound ids are Kiln's (1..2^32-1, never reused within a process); the game's instance id behind a handle is
 *    generation-checked, so a stale handle never touches a reused game instance. A finished handle reads STOPPED for at
 *    least 60 s, then NONE.
 * Fail soft
 *  - Unknown build or missing symbols: the service is not registered (feature audio.play off), or voiceover_play /
 *    narrate return 0 (features audio.voiceover / audio.narration off). Nothing is hooked that is not resolved.
 * Owners
 *  - Call stop_owner when an owner goes away (Kiln.Audio does for mods). Since 0.2.0-dev.32.25 (bugs-1206) the service
 *    also does it by itself when the core revokes an owner (owner_revoke: a mod unloading, a plugin whose start failed, a
 *    stopped Greeneye generation; kiln.hooks' owner cleanup), with a 50 ms fade, and that owner's later play,
 *    voiceover_play and narrate return 0. */
#ifndef KILN_AUDIO_H
#define KILN_AUDIO_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_AUDIO_SERVICE "kiln.audio"
#define KILN_AUDIO_VERSION 1u

typedef uint32_t KilnSound; /* 0 = none */

/* keen::SoundSceneType: the game's sound scenes (each with its own voices, listener and the user's volume slider). */
enum {
    KILN_AUDIO_SCENE_MUSIC = 0,     /* 8 voices: music (Kiln's music slot plays here) */
    KILN_AUDIO_SCENE_UI = 1,        /* 128 voices: 2D interface sounds */
    KILN_AUDIO_SCENE_GAME = 2,      /* 8192 instances / 128 voices: the world (positional) */
    KILN_AUDIO_SCENE_AMBIENCE = 3,  /* 1024 instances / 128 voices: ambience beds */
    KILN_AUDIO_SCENE_CHARACTER = 4, /* character creation */
    KILN_AUDIO_SCENE_VOICECHAT = 5, /* voice chat (not for mods) */
    KILN_AUDIO_SCENE_LORE = 6,      /* 2 voices: lore narration (ducks Music and Game) */
    KILN_AUDIO_SCENES = 7,
};

/* KilnAudioPlay.flags */
enum {
    KILN_AUDIO_AT = 1u,         /* `position` is set: start there (world position, metres) */
    KILN_AUDIO_FOLLOW = 2u,     /* follow client-world `entity`: start at its CurrentTransform, move with it every
                                   client step, stop (100 ms fade) when it is gone. Waits for a client-world step */
    KILN_AUDIO_VERIFY = 4u,     /* with FOLLOW and AT: `position` is where the entity should be (e.g. the server's view
                                   of an entity of the same id). Follow only if the client's entity is within
                                   verify_radius of it; else play at `position` without following (no id mapping),
                                   since 0.2.0-dev.33.28 until the entity is that near while the sound plays */
    KILN_AUDIO_MUSIC_SLOT = 8u, /* Kiln's music slot: stops the sound previously started with this flag (fade_in_ns,
                                   at least 250 ms) */
};

typedef struct KilnAudioPlay {
    uint32_t size;          /* sizeof(KilnAudioPlay) */
    uint32_t flags;         /* KILN_AUDIO_AT / FOLLOW / VERIFY / MUSIC_SLOT */
    uint8_t cue[16];        /* SoundContainerResource GUID, game byte order (.NET Guid.ToByteArray()) */
    uint32_t scene;         /* KILN_AUDIO_SCENE_* */
    KilnEntity entity;      /* FOLLOW: a client-world entity (on a host the ids equal the server world's) */
    KilnVec3 position;      /* AT: metres */
    float volume;           /* 0..1, multiplies the cue's own volume and the user's scene slider */
    float verify_radius;    /* VERIFY: metres (0 = 10) */
    int64_t fade_in_ns;     /* > 0: start silent and fade to `volume`, linearly; kiln.audio steps the fade itself
                               (set_volume), since 0.2.0-dev.33.24: until then it was instant */
} KilnAudioPlay;

/* state() */
enum {
    KILN_SOUND_NONE = 0,    /* unknown or expired handle */
    KILN_SOUND_PENDING = 1, /* queued: not started yet (waiting for the main thread, a client step or the manager) */
    KILN_SOUND_PLAYING = 2, /* the game's instance exists (a looping cue stays here until stop) */
    KILN_SOUND_STOPPED = 3, /* ended, stopped, or silent (see KilnSoundInfo.reason) */
    KILN_SOUND_FAILED = 4,  /* never started (see KilnSoundInfo.reason) */
};

/* KilnSoundInfo.reason */
enum {
    KILN_AUDIO_END_NONE = 0,
    KILN_AUDIO_END_FINISHED = 1,      /* the game's instance ended (one-shot done) */
    KILN_AUDIO_END_STOPPED = 2,       /* stop / stop_owner / voiceover_stop */
    KILN_AUDIO_END_ENTITY_GONE = 3,   /* FOLLOW: the entity disappeared (or the client world ended) */
    KILN_AUDIO_END_START_FAILED = 4,  /* SoundStart returned 0: unknown cue, no data, voice limit, bad scene */
    KILN_AUDIO_END_NO_SYSTEM = 5,     /* the sound system or scenes were never captured */
    KILN_AUDIO_END_TIMEOUT = 6,       /* waited 10 s (no client world for FOLLOW, no voice-over manager, a voice-over
                                         resource that never loaded) */
    KILN_AUDIO_END_REPLACED = 7,      /* another line took the voice-over channel / the music slot */
    KILN_AUDIO_END_SILENT = 8,        /* voice-over: the line has no cue for the player's voice language (as the game,
                                         Kiln plays nothing; a mod's cook may fill slots from another language) */
    KILN_AUDIO_END_REFUSED = 9,       /* narration: the lore queue did not take it (auto-play "never", queue full) */
    KILN_AUDIO_END_WORLD_ENDED = 10,  /* the client world ended (Game/Ambience-scene sounds and voice-over stop) */
    KILN_AUDIO_END_NOT_FOUND = 11,    /* voice-over: no VoiceoverResource with that GUID */
};

/* KilnSoundInfo.kind */
enum {
    KILN_AUDIO_KIND_SOUND = 1,
    KILN_AUDIO_KIND_VOICEOVER = 2, /* the dialogue channel */
    KILN_AUDIO_KIND_NARRATION = 3, /* the lore queue */
};

/* KilnSoundInfo.flags */
enum {
    KILN_AUDIO_INFO_FOLLOWING = 1u,  /* the position follows the entity */
    KILN_AUDIO_INFO_UNMATCHED = 2u,  /* VERIFY failed: played at `position` without following */
    KILN_AUDIO_INFO_FADE_IN = 4u,
    KILN_AUDIO_INFO_QUEUED = 8u,     /* narration: in the lore queue behind another line */
};

typedef struct KilnSoundInfo {
    uint32_t size;          /* set by the caller: sizeof(KilnSoundInfo) */
    uint32_t state;         /* KILN_SOUND_* */
    uint32_t kind;          /* KILN_AUDIO_KIND_* */
    uint32_t reason;        /* KILN_AUDIO_END_* (STOPPED / FAILED) */
    uint32_t flags;         /* KILN_AUDIO_INFO_* */
    uint32_t scene;         /* KILN_AUDIO_SCENE_* */
    uint32_t instance;      /* the game's instance id (0 = none) */
    uint32_t thread;        /* thread id that made the game call (the main thread) */
    KilnEntity entity;
    uint32_t language_slot; /* voice-over / narration: slot played 0 en, 1 de, 2 fr, 3 es, 4 zh (0xFFFFFFFF = n/a) */
    uint64_t queued_ms, started_ms, ended_ms; /* GetTickCount64; 0 = not yet */
    KilnVec3 position;      /* last position set (AT / FOLLOW) */
} KilnSoundInfo;

/* KilnAudioStatus.flags */
enum {
    KILN_AUDIO_HAS_PLAY = 1u,       /* feature audio.play */
    KILN_AUDIO_HAS_VOICEOVER = 2u,  /* feature audio.voiceover */
    KILN_AUDIO_HAS_NARRATION = 4u,  /* feature audio.narration */
    KILN_AUDIO_SYSTEM = 8u,         /* the sound system and its scenes are captured (boot hook ran) */
    KILN_AUDIO_MANAGER = 16u,       /* the voice-over manager is running (in game) */
    KILN_AUDIO_FRAMES = 32u,        /* a main-thread drain runs (kiln.ui frames or client steps) */
    KILN_AUDIO_PROBE = 64u,         /* the SoundStart probe (counts the game's own calls per thread) was installed: it counts
                                       the first 30 s after the game's first sound, or all session with KILN_AUDIO_PROBE set */
};

typedef struct KilnAudioStatus {
    uint32_t size;                  /* set by the caller: sizeof(KilnAudioStatus) */
    uint32_t flags;                 /* KILN_AUDIO_* above */
    uint32_t scenes[KILN_AUDIO_SCENES];    /* the game's scene ids (0 = not captured) */
    uint32_t listeners[KILN_AUDIO_SCENES];
    uint32_t main_thread;           /* thread id of the drains */
    uint32_t voice_language;        /* keen::LanguageId of the voice-over setting (1 en-us, 3 de-de, 5 fr-fr, 7 es-es,
                                       20 zh-cn; others play English), 0 = not seen yet */
    float voice_volume;             /* the voice-over volume the manager applies */
    uint32_t voice_scene, lore_scene;
    uint32_t lore_mode;             /* the lore auto-play mode byte (0 play now, 1 queue, 2+ never) [hyp] */
    uint32_t lore_queued;           /* entries in the lore queue */
    uint32_t live;                  /* handles PENDING or PLAYING */
    uint32_t game_threads;          /* distinct threads seen calling SoundStart (the game's own calls) */
    uint64_t played, failed;        /* Kiln starts that worked / failed since boot */
    uint64_t game_starts;           /* the game's own SoundStart calls (probe; its window, see KILN_AUDIO_PROBE) */
    uint64_t game_starts_off_main;  /* ... of them not on the main thread */
    uintptr_t system;               /* SoundSystem* (diagnostics) */
} KilnAudioStatus;

/* ---- the game's vibration sounds (since 0.2.0-dev.32.37, mod API 0.2.56; kiln#251, docs/re/pad-rumble.md) ----
 * Enshrouded's controller vibration is sound-driven: a sound container with gamepadVibration on also plays its sound
 * (or the clip of its extraRumble entry) on a "gamepad vibration" output, for a pad that takes audio as haptics. On PC
 * that output is never created, so nothing vibrates. kiln.audio reports each such sound at the moment the game decides
 * to send it there (on PC too), so a mod or Kiln's own "Controller rumble" setting can drive the motors
 * (kiln.ui.input rumble_play). Only sounds the game plays for this client's player reach it (the game's own choice: a
 * container's gamepadVibration and the play's "for the local pad" flag). */

/* KilnAudioVibration.flags */
enum {
    KILN_AUDIO_VIBRATION_POSITIONAL = 1u,   /* it plays at `position` (the container's hasPosition) */
    KILN_AUDIO_VIBRATION_EXTRA_RUMBLE = 2u, /* `sound` is the container's extraRumble clip, not the sound it plays */
    KILN_AUDIO_VIBRATION_DURATION = 4u,     /* duration_ns and name come from the clip's loaded resource */
    KILN_AUDIO_VIBRATION_LISTENER = 8u,     /* `listener` holds the local player's position (its last client step) */
};

typedef struct KilnAudioVibration {
    uint32_t size;          /* sizeof(KilnAudioVibration) */
    uint32_t flags;         /* KILN_AUDIO_VIBRATION_* */
    uint8_t sound[16];      /* the SoundResource played as vibration (game byte order) */
    float intensity;        /* the container's vibration intensity (gamepadVibrationIntensity: 1 in most, up to 10) */
    float min_distance;     /* the container's distances (meters), when positional */
    float max_distance;
    uint32_t reserved0;     /* Kiln's opaque sound-container token for repeat detection. Zero on older hosts. */
    int64_t duration_ns;    /* the clip's length; 0 when unknown */
    KilnVec3 position;      /* where it plays (meters, world), when positional */
    char name[64];          /* the clip's debug name (UTF-8, NUL-terminated, may be cut or empty) */
    KilnVec3 listener;      /* the local player's position (meters, world) at the client world's last step, when
                               KILN_AUDIO_VIBRATION_LISTENER (in game with a spawned player; a host and a joined client) */
} KilnAudioVibration;       /* 160 bytes */

/* fn(vibration, user) on the thread the game starts the sound on (expected to be its main thread; status_json's
 * vibration.offMain counts calls on another thread), inside its sound call: decide at once, no waiting, no game calls (kiln.ui.input
 * rumble_play is fine: it never waits for the controller). */
typedef void(KILN_CALL* KilnAudioVibrationFn)(const KilnAudioVibration* vibration, void* user);

/* ---- the sounds the game starts (since 0.2.0-dev.33.28) ----
 * Every sound the game itself is about to start on this client; Kiln's and mods' own (play) are not in it. A subscriber
 * reads whose it is and may change its volume before it starts. */
#define KILN_AUDIO_GAME_SOUND_POSITIONAL 0x1u /* position is set */
#define KILN_AUDIO_GAME_SOUND_ANIMATION 0x2u  /* from an animation's notifier event (a clip's or an action's) */
#define KILN_AUDIO_NO_SCENE 0xFFFFFFFFu

typedef struct KilnAudioGameSound {
    uint32_t size;       /* sizeof(KilnAudioGameSound) */
    uint32_t flags;      /* KILN_AUDIO_GAME_SOUND_* */
    uint8_t cue[16];     /* SoundContainerResource GUID, game byte order */
    uint32_t scene;      /* KILN_AUDIO_SCENE_*; KILN_AUDIO_NO_SCENE for a scene Kiln does not know */
    KilnEntity entity;   /* whose sound: the entity the game names as its source, else the one it follows; 0: it names none */
    KilnEntity attached; /* the entity the sound is attached to (it moves with it); 0: played at a place */
    float volume;        /* [in/out] what the game asks for (0..1). Write it to change this sound; 0 silences it */
    KilnVec3 position;   /* metres; with KILN_AUDIO_GAME_SOUND_POSITIONAL */
} KilnAudioGameSound;    /* 64 bytes */

/* fn(sound, user) on the thread the game starts the sound on, inside its sound call: decide at once, no waiting, no
 * game calls. */
typedef void(KILN_CALL* KilnAudioGameSoundFn)(KilnAudioGameSound* sound, void* user);

/* Since 0.2.0-dev.33.37 (as in 1.0). A game track in the Music scene. Direct ambient tracks have a clip but no container. */
typedef struct KilnAudioTrack {
    uint8_t cue[16];
    uint8_t clip[16];
    uint64_t age_ns;
    char name[64];
} KilnAudioTrack;

typedef struct KilnAudioApi {
    KilnServiceHeader header; /* { sizeof(KilnAudioApi), KILN_AUDIO_VERSION } */
    KilnResult(KILN_CALL* status)(KilnAudioStatus* out);
    /* A cue in a scene: 2D (no AT/FOLLOW), at a position, or following an entity. 0 = refused (invalid argument, more
     * than 4096 live handles). Everything else is reported through the handle's state. */
    KilnSound(KILN_CALL* play)(KilnOwner owner, const KilnAudioPlay* request);
    /* fade_ns 0 = the game's default (immediate); typical 20..100 ms. A PENDING handle never starts. */
    KilnResult(KILN_CALL* stop)(KilnSound sound, int64_t fade_ns);
    /* volume 0..1 (clamped; INVALID_ARGUMENT when not finite). fade_ns > 0: kiln.audio fades from the volume now (a fade
     * running is cut where it stands) to `volume`, linearly over fade_ns, handing the game the value for the time in each
     * main-thread drain with a fade of 0: the game's SoundSetVolume ignores its own fade argument on every known client
     * build (since 0.2.0-dev.33.24; before, the change was instant). Stop fades stay the game's. A PENDING sound starts at
     * the new volume (or fades in to it). UNAVAILABLE: a voice-over line or narration (the player's setting). */
    KilnResult(KILN_CALL* set_volume)(KilnSound sound, float volume, int64_t fade_ns);
    /* Moves the sound (and ends FOLLOW). */
    KilnResult(KILN_CALL* set_position)(KilnSound sound, const KilnVec3* position);
    uint32_t(KILN_CALL* state)(KilnSound sound);
    KilnResult(KILN_CALL* info)(KilnSound sound, KilnSoundInfo* out);
    /* Stops every sound and voice-over line `owner` started; returns how many. */
    uint32_t(KILN_CALL* stop_owner)(KilnOwner owner, int64_t fade_ns);

    /* ---- voice-over (in game; features audio.voiceover / audio.narration) ----
     * voiceover_play: a VoiceoverResource line on the game's dialogue channel (what NPC dialogue uses): the player's
     *   voice language, the voice-over volume, one line at a time (replaces the current one). `speaker` (client-world
     *   entity, 0 = none): the game keeps the line at that entity; `position` (or NULL): where to start it.
     * voiceover_stop: stops the dialogue line if Kiln started it.
     * narrate: a VoiceoverResource line through the lore queue (LoreVoiceover scene: music and game sounds duck), as
     *   lore readings do; name/description are loca tag ids the game's lore UI may show (0 = none). A line without a
     *   cue for the player's voice language is not queued (STOPPED, reason SILENT): the game would keep such an
     *   entry at the head of its queue.
     * Both return 0 when the feature is off. */
    KilnSound(KILN_CALL* voiceover_play)(KilnOwner owner, const uint8_t voiceover[16], KilnEntity speaker,
                                         const KilnVec3* position);
    KilnResult(KILN_CALL* voiceover_stop)(int64_t fade_ns);
    KilnSound(KILN_CALL* narrate)(KilnOwner owner, const uint8_t voiceover[16], uint32_t name_loca,
                                  uint32_t description_loca);

    /* Diagnostics as JSON (status, live handles, the game's SoundStart threads). out_len gets the full length. */
    KilnResult(KILN_CALL* status_json)(char* buffer, size_t capacity, size_t* out_len);

    /* ---- since 0.2.0-dev.32.37 (mod API 0.2.56): the game's vibration sounds (above); check header.size ----
     * subscribe_vibration: fn for every vibration sound from now on (kiln.audio hooks the game only while someone
     *   listens). fn and out both NULL: only asks (KILN_OK: available; nothing is subscribed or hooked).
     *   INVALID_ARGUMENT: one of fn and out NULL. UNAVAILABLE: this build's vibration site was not found (feature
     *   audio.vibration off). KILN_ERR_REVOKED: the owner retired (its subscriptions end with it).
     * unsubscribe_vibration: ends one (KILN_OK: a call in flight has ended). So the callback must return: this waits for
     *   it, except inside a vibration callback, where it returns at once. Do not call it while you hold a lock the
     *   callback takes. NOT_FOUND: not a live subscription.
     * Any thread. */
    KilnResult(KILN_CALL* subscribe_vibration)(KilnOwner owner, KilnAudioVibrationFn fn, void* user, KilnHandle* out);
    KilnResult(KILN_CALL* unsubscribe_vibration)(KilnHandle subscription);

    /* ---- since 0.2.0-dev.33.28 (appended; check header.size >= offsetof(KilnAudioApi, volume) + sizeof(void*)) ----
     * volume: the get of play's volume and set_volume: the sound's volume now, 0..1, in set_volume's terms (not times the
     *   cue's own volume or the player's slider); during a fade, the point the fade has reached, as the drains hand it to
     *   the game. A PENDING sound: the volume it starts at (0 with fade_in_ns). KILN_ERR_NOT_FOUND: unknown or expired
     *   handle, or the sound has ended (also once a stop was asked for, as state reads it, and once its owner was
     *   revoked). KILN_ERR_UNAVAILABLE: a voice-over line or narration (their volume is the player's setting).
     *   KILN_ERR_INVALID_ARGUMENT: out NULL. Any thread. */
    KilnResult(KILN_CALL* volume)(KilnSound sound, float* out);

    /* ---- since 0.2.0-dev.33.28 (appended; check header.size >= offsetof(KilnAudioApi, pitch) + sizeof(void*)) ----
     * set_pitch: the playback speed of a sound, 1 = as recorded (2: twice as fast and an octave up). It replaces the pitch
     *   the cue started with (the game keeps one number per voice). Above 0; clamped to 0.01..16. fade_ns: Kiln steps
     *   from the pitch set before (from 1 when none was) to this one, as set_volume's fade. On a PENDING sound it starts at
     *   this pitch. KILN_OK on an ended sound (nothing happens). KILN_ERR_NOT_FOUND: unknown or expired handle.
     *   KILN_ERR_UNAVAILABLE: a voice-over line or narration, or this game build has no pitch setter (feature
     *   audio.pitch off). KILN_ERR_INVALID_ARGUMENT: pitch not a number above 0. Any thread.
     * pitch: the get: the pitch set (during a fade, the point it has reached), or 0 when none was set and the sound plays
     *   at its cue's own. NOT_FOUND / UNAVAILABLE as volume (but not for a missing setter: 0). Any thread. */
    KilnResult(KILN_CALL* set_pitch)(KilnSound sound, float pitch, int64_t fade_ns);
    KilnResult(KILN_CALL* pitch)(KilnSound sound, float* out);

    /* ---- since 0.2.0-dev.33.28 (appended; check header.size >= offsetof(KilnAudioApi, unsubscribe_game_sound) +
     * sizeof(void*)) ----
     * subscribe_game_sound: fn for every sound the game starts from now on (above; kiln.audio hooks the game only while
     *   someone listens). fn and out both NULL: only asks (KILN_OK: available; nothing is subscribed or hooked).
     *   INVALID_ARGUMENT: one of fn and out NULL. UNAVAILABLE: this build's sites were not found (feature
     *   audio.game_sounds off). KILN_ERR_REVOKED: the owner retired (its subscriptions end with it).
     * unsubscribe_game_sound: ends one (KILN_OK: a call in flight has ended). NOT_FOUND: not a live subscription. */
    KilnResult(KILN_CALL* subscribe_game_sound)(KilnOwner owner, KilnAudioGameSoundFn fn, void* user, KilnHandle* out);
    KilnResult(KILN_CALL* unsubscribe_game_sound)(KilnHandle subscription);

    /* 1.0, client only. Check header.size through load_state. A hold multiplies the game's music only.
     * Lowest wins. Zero timeout means until released. A read also requests a fresh snapshot on the next drain. */
    KilnHandle(KILN_CALL* hold_music)(KilnOwner owner, float volume, int64_t down_ns, int64_t up_ns,
                                     int64_t timeout_ns, uint32_t through_menu);
    void(KILN_CALL* release_music)(KilnHandle hold);
    uint32_t(KILN_CALL* music_held)(KilnHandle hold);
    size_t(KILN_CALL* music_read)(float* gain, KilnAudioTrack* tracks, size_t capacity);
    /* An ordered array of plays (no music slot). Layer zero doubles as the group id. Read failure on the
     * layer's get_info. Zero wait means fail on the first mixer check with a take still loading. */
    KilnResult(KILN_CALL* play_group)(KilnOwner owner, const KilnAudioPlay* plays, uint32_t count, int64_t wait_ns,
                                     KilnSound* layers);
    void(KILN_CALL* stop_group)(KilnSound first);
    /* Keep every take of a cue resident until release or owner retirement. 0 missing, 1 loading, 2 loaded. */
    KilnHandle(KILN_CALL* preload)(KilnOwner owner, const uint8_t cue[16]);
    void(KILN_CALL* release_preload)(KilnHandle request);
    uint32_t(KILN_CALL* load_state)(KilnHandle request);
} KilnAudioApi;

#ifdef __cplusplus
}
#endif
#endif
