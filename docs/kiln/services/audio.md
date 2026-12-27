# kiln.audio / Kiln.Audio: sounds, music, voice-over and narration

Play a mod's sounds (or the game's) from code: 2D, at a position, on an entity, as music, and voice-over lines with
subtitles, through Keen's own sound system in the game client. Forge: `SoundEvent` + `Level.playSound` /
`SoundManager.play`. Research: `docs/re/audio.md`; making the sounds:
`docs/kiln/modding/sounds.md` (tools/soundcook, sample `mods/samples/SoundSample`).

| Layer | Where |
|---|---|
| Symbols | `sigdb/symbols/client.d/audio.json` (standalone client file): features `audio.mixer`, `audio.play`, `audio.voiceover`, `audio.narration` |
| C table | `native/core/abi/services/kiln_audio.h` (`kiln.audio` v1) |
| Native | `native/services/audio/` → `kiln/services/kiln-audio.dll` (client only; on a dedicated server it returns "unavailable" at boot and hooks nothing) |
| Managed | `managed/services/Kiln.Audio/` → `kiln/host/Kiln.Audio.dll` (namespace `Kiln`: `Sound`, `Voiceover`, `SoundId`, `VoiceoverId`, `SoundHandle`, `Audio`, `GamepadVibrationEvent`) |
| Network | Kiln channel `kiln:audio` v1, `required: false` (never blocks a join) |
| Test | `mods/tests/audio-test` (`build.sh`: the mod + its own test tones) |

Status: offline and lab-verified; the boot capture, the thread rule and the voice-over manager hook seen
running in a real client (passive, see "Verification"); playback needs the manual test below.

## C# (mods)
```xml
<ProjectReference Include="…/managed/services/Kiln.Audio/Kiln.Audio.csproj" Private="false" ExcludeAssets="runtime" />
```
```csharp
using Kiln;

// cues of this mod, by the names in its cook recipe (assets/cooked/audio.json; else UUIDv5 of assets/cook.json)
var chime = SoundId.Named(Context, "ui_chime");
var hum = SoundId.Named(Context, "hum_loop");
var vanilla = SoundId.Of("b096387a-cc73-475a-bacd-69ce8cad9fc9");     // any cue by GUID
var other = SoundId.Named("soundsample", "blip_3d");                 // another loaded mod's cue

SoundHandle h = Sound.Play2D(chime);                                   // UI style (scene: the cue's cooked default, else Ui)
Sound.PlayAt(other, new WorldPosition(x, y, z), volume: 0.8f);         // positional, Game scene
var loop = Sound.PlayOn(hum, Client.LocalPlayer);                       // follows the entity, stops when it is gone
Sound.SetVolume(loop, 0.3f, TimeSpan.FromMilliseconds(200));
float? now = Sound.VolumeOf(loop);                                     // the volume Kiln last set, mid-fade too (0.2.0-dev.33.28)
Sound.Stop(loop, TimeSpan.FromMilliseconds(100));
Sound.PlayMusic(SoundId.Named(Context, "music_track"), 0.8f, TimeSpan.FromSeconds(1));  // Kiln's music slot
bool on = Sound.IsPlaying(h);                                          // Pending or Playing
SoundInfo? i = Sound.Info(h);                                          // state, reason, scene, instance, thread, position
Sound.StopAll();                                                       // this mod's sounds
Sound.Replace(vanilla, chime);                                         // run-time cue override (Kiln.Assets)

var line = VoiceoverId.Named(Context, "greeting");
Voiceover.Play(line, speaker: npc);                                    // dialogue channel, subtitles from the cook
Voiceover.Narrate(VoiceoverId.Named(Context, "narration_intro"));     // lore queue
Voiceover.Stop();
```

### Behaviour
- **Any thread, one game thread.** Every call returns at once with a handle in `Pending`. kiln.audio runs the game call
  on the game's main thread: sounds in the drain after the next UI frame (kiln.ui.tick, so menus work too) or before
  the next client-world step, whichever comes first; voice-over inside the game's voice-over update. No game sound
  function is ever called from another thread (`docs/re/audio.md` 3.2: no locks in the start path).
- **States** (`Sound.State`): `Pending` → `Playing` (the game's instance exists) → `Stopped` (`Finished`, `Stopped`,
  `EntityGone`, `Replaced`, `Silent`, `WorldEnded`) or `Failed` (`StartFailed`, `NoSoundSystem`, `TimedOut`,
  `NotFound`, `Refused`). `IsPlaying` = `Pending` or `Playing`; one-shots go true → false by themselves, loops stay
  true until `Stop`. After `Stop`, `IsPlaying` is false and `Info` reads `Stopped`/`Stopped` at once. Finished handles
  are kept 60 s, then `None`.
- **Cooked lengths.** kiln.audio reads a sound as playing while the game's instance exists. In a client, mods' streamed
  takes (over 1 s) kept theirs for seconds or until the world ended (a 2 s tone read `Playing` 11 s, 15 s and 74 s; a
  2.4 s narration held the lore queue 14.7 s, with music ducked and the next line waiting). Up to 0.2.0-dev.33.26 the
  game refused such a take, and a voice without its take never ends (`docs/re/audio.md` 3.4). One that plays should end by
  itself, which no client has shown yet. As a safeguard, a one-shot of a mod's cooked audio (a cue without `loop`, a
  voice-over line, a narration) that still plays its cooked length plus a margin (a quarter of it, at least 0.5 s) after
  it started is stopped with a 30 ms fade and reads `Stopped`/`Finished` (kiln.log `#N still playing ... past its cooked
  length (... ms): ended (the game did not end it)`). A cue whose pitch can go below 1 has that length divided by its
  lowest pitch first (kiln.log `... past its cooked length at its lowest pitch (... ms)`), read from the cue Kiln serves,
  so packages cooked earlier count too; a dedicated server reads it from `audio.json` (below). The game's own cues have no cooked length and keep the instance rule.
- **Never heard.** When the game has read the blob of none of that cue's takes (kiln.assets knows for streamed takes it
  serves), the sound cannot have been heard: it reads `Failed`/`StartFailed` with a warning (`... ended, never heard (the
  game never read its sound)`). Where Kiln cannot see the reads (the game reads Kiln's content file itself), a take of
  1 s or less, a game take among the cue's, or a take that a reload gave other bytes after the game had read the earlier
  ones (it may still play those): `Finished`, as before.
- **Unknown cues.** `SoundStart` hands out an instance for any GUID, one that never plays and never ends. A cue that is in
  neither the game's cue catalog nor a mod's (kiln.assets) fails at once: `Failed`/`NotFound`.
- **Handles** are Kiln ids (never reused); the game's instance id behind one is generation-checked by the game, so a
  stale handle never touches another sound.
- **Volume** 0..1 multiplies the cue's own volume and the player's slider for the scene. `PlayMusic` fades in and stops
  the previous Kiln track (fade ≥ 250 ms).
- **Fades** (since 0.2.0-dev.33.24). The game's `SoundSetVolume` takes a fade but never reads it (`docs/re/audio.md`,
  "SoundSetVolume's fade"), so until 0.2.0-dev.33.24 a `SetVolume` fade and a play's fade-in were instant. kiln.audio now
  steps them itself: linear from the volume heard when the call lands to the target, over the fade's length, by the
  clock (a frame-rate change does not change the curve). Each drain hands the game the current value, so a fade moves
  in steps of one frame (UI frame or client step). A new `SetVolume` during a fade starts from the current stepped
  value; a sound that ends mid-fade (it finishes, `Stop`, world end, mod unload) drops its fade. Stop fades stay the
  game's own (`SoundStop` reads its fade). A fade-in of a streamed take that is still loading runs on the clock, so the
  part that passes before its audio begins is not heard.
  `Sound.VolumeOf(h)` (since 0.2.0-dev.33.28) reads the volume Kiln last set, the current point of a fade included; null
  when the handle is not live.
- **Scenes** (`SoundScene`): Music, Ui, Game (the world), Ambience, LoreVoiceover. `Play2D` uses the cue's cooked
  `playScene` (Ui/Music/Ambience; `Game` would sit at the origin, so it becomes Ui). `PlayAt`/`PlayOn` use Game.
  Since 0.2.0-dev.32.16 these public Kiln ids translate by `keen::SoundSceneType` name at the client boundary, with one cached mapping. A missing or ambiguous scene refuses its own playback (`SoundHandle.None`, with a warning in `kiln.log`); other named scenes still play. `Sound.Info` returns null for an unnameable scene, and the corresponding `Sound.Status.Scenes` entry is 0 when it cannot be mapped. Relay messages keep Kiln's stable ids.
- **PlayOn** follows the entity's transform every client step (`SoundSetPosition`) and stops with a 100 ms fade when
  the entity is gone. It waits for a client step (in game). `SetPosition` ends following.
- **World end.** When the client world stops, Kiln's Game/Ambience sounds, following sounds and voice-over lines stop
  (`WorldEnded`). Music and Ui sounds go on into the menu.
- **Mod unload**: its sounds stop (50 ms fade), its subtitle lines go, its `Replace` overrides are removed by
  Kiln.Assets.
- **Replace read back** (since 1.0): `Sound.ReplacementOf(cue)` is the cue the calling mod's `Sound.Replace` made `cue` play, or
  null: it replaced nothing there, `Restore` undid it, kiln.assets is off (`Replace` answered false), or a late call of a mod that
  has unloaded. It is the caller's own, as `Replace` and `Restore` act on the calling mod's override: another mod's replacement of
  the same cue reads in that mod, and one layered above this mod's isn't seen here (the asset registry, `Assets.Registry`, names
  the winner). A replacement made another way (an `assets.json` override, or Kiln.Assets directly) isn't one of `Replace`'s, nor
  is a removal made that way. Any thread: the mod's tick, its own thread or a task it started; null outside mod code.
- **Fail soft**: no kiln.audio (dedicated server, unknown build, symbols missing) → `Sound.Status` null, client calls
  return `SoundHandle.None`; an unknown cue ends `Failed`/`StartFailed`.

### Pitch (since 0.2.0-dev.33.28)
`Sound.SetPitch(h, pitch, fade)` changes a playing sound's pitch, which is its **speed**: 1 is the sound as recorded,
2 twice as fast and an octave up, 0.5 half as fast and an octave down (clamped to 0.01..16). The game keeps one pitch per
voice, so this **replaces** the pitch the cue started with, its random part included. A fade is stepped by Kiln like a
volume fade, from the pitch set before, from 1 when none was. `Sound.PitchOf(h)` reads it back; null while no pitch was
set (the sound plays at the cue's own). A voice-over line or narration keeps the manager's. A sound that hasn't started
starts at the pitch within a frame of its take being loaded. A cooked one-shot played slower is not cut at its cooked
length (see "Cooked lengths"). A game build without the pitch setter (feature `audio.pitch`) ignores the call.

### A loop on a creature, heard by others (`Sound.PlayLoopOn`, since 0.2.0-dev.33.28)
Two ways to have every nearby player hear a creature's loop:
- **Each client plays it** (the mod has a client part that knows which creature it is): `Sound.PlayOn` on each. It
  follows the entity, ends when the entity is gone and stops with the mod. Change it with `SetVolume` and `SetPitch`.
- **The server plays it**: `Sound.PlayLoopOn`. Unlike a server's `PlayOn`, which reaches who is near at that moment, it
  is told to every Kiln client that comes near later as well (twice a second), with the volume and pitch as last set; a
  client that goes past one and a half times the radius is told to stop. Since 0.2.0-dev.33.31 Kiln looks ten times a
  second who is near a creature in fast flight (from 20 m/s).
  **Keep one and a half times the radius inside the distance at which the game shows the creature.** A client whose game
  drops the creature while its player is still that near loses the loop until the player has been farther away once.

```csharp
// server code (tick thread): a wind loop on a flying creature, heard by everyone within 80 m, whenever they arrive
var wind = SoundId.Named(Context, "wind_loop");                 // a cue cooked with "loop"
var h = Sound.PlayLoopOn(wind, creature, volume: 0.4f, radius: 80f);

// each step or so, by how fast it flies (0..1): the fade covers the gap between two calls
Sound.SetVolume(h, 0.2f + 0.8f * speed, TimeSpan.FromMilliseconds(100));
Sound.SetPitch(h, 0.8f + 0.5f * speed, TimeSpan.FromMilliseconds(100));

Sound.Stop(h, TimeSpan.FromMilliseconds(300));                  // it landed; gone creatures and unloads end it anyway
```

On a client `PlayLoopOn` is `PlayOn` (that player's own sound). A cue that doesn't loop is sent once, as `PlayOn` sends
it. `SetPosition` ends following and moves the loop for everyone. A Kiln client from before 0.2.0-dev.33.28 hears the
loop too, at the cue's own pitch.

### Server side (relay)
On a hosting client only the server world's tick thread counts as server code; the main thread, the client thread and thread-pool
continuations play on the host's own client (a thread-pool call used to count as server code, and `PlayOn` threw there).
Server code (a dedicated server, or a hosting client's server thread; tick thread) calls the same methods:
`PlayAt(cue, at, volume, radius)` (Kiln clients within `radius`, default the cue's max distance or 60 m), `PlayOn`,
`PlayFor(player, cue)`, `PlayMusic`, `Play2D` (everyone), `Stop`, `SetVolume`, `SetPosition` (both since 0.2.0-dev.33.28),
`Voiceover.Play/PlayFor/Narrate/NarrateFor/Stop`.
They become `kiln:audio` messages; vanilla clients have no channel and hear nothing new. A hosting client's own
player is not a network peer, so the host plays the server's sounds itself. The handle is remote
(`SoundHandle.IsRemote`): it can be stopped, moved and given a new volume, not observed (`IsPlaying` false). Server `Sound.Available` is true when a
Kiln client with the channel is connected (or the host can play locally).

`SetVolume` and `SetPosition` on a remote handle reach the clients that play it (a 2D sound for one player: that player);
the clients step the fade. Off the tick thread they go out with the next server tick, in call order; on it, at once
(after any queued before). `Stop` on a remote handle stays tick-thread (it throws elsewhere, before it changes
anything; a host's client thread may call it, and the others get it with the next tick). `Sound.VolumeOf` on the server reads the last volume sent (a fade's target: the server does not see the
clients step it). The server keeps that per sound until it is stopped, its mod unloads, the next `PlayMusic` replaces a
music track, a mod's cooked one-shot has played its length plus the cooked-length margin, or, for a Game or Ambience sound
and a `PlayOn` one, its hosted world closes (a client's world end stops those; a mod for both sides stays loaded, and its
sounds of the world before read null in the menu and the next world; a Music or Ui sound plays on into the menu). A sound whose end it
cannot know (any game cue, a loop) reads its last volume until one of those, also after it has ended on the clients;
the server keeps 4096 of those (past that the game's own cues go first, oldest first, and a mod's cue cooked with `loop`
or the music track last; a `PlayLoopOn` sound is always kept), and one it has let go of reads null and is not stopped on the clients when its mod unloads.
The server has no read of a remote handle's position: where it plays is the clients' (`Info` there), and a `PlayOn`
sound follows its entity, whose position the server reads itself.

When a mod unloads, the server stops its relayed sounds on the clients too (50 ms fade), as a client does with its own
(since 0.2.0-dev.33.28: before, a relayed loop played on). The stops go out from the next server tick, at most 256 a tick, and
none for a cooked one-shot whose length has run out; when the server stops (or a hosted world closes) no tick follows,
so they go out at once, with any an earlier unload left waiting (a music or UI sound would otherwise play on in a client's
menu). An older client gets them too (`Stop` is
message 2). A late call (code of a mod that has unloaded) relays nothing (since 1.0).
Relayed voice-over lines play out: the relay has no stop for one line (`Voiceover.Stop` stops them all).

Messages (`AudioRelay.cs`, little-endian): 1 `Play` {u8 kind (0 2D-for-player, 1 at, 2 on, 3 music, 4 2D), u8 scene,
Guid cue, f64 x y z, u32 entity, f32 volume, i64 fadeNs, u32 token}; 2 `Stop` {u32 token, i64 fadeNs}; 3 `Voice` {u8
kind (1 line, 2 narrate, 3 stop all), Guid line, u32 speaker, bool hasPosition, f64 x y z, u32 token, i64 fadeNs};
since 0.2.0-dev.33.28, 4 `Volume` {u32 token, f32 volume, i64 fadeNs}, 5 `Position` {u32 token, f64 x y z} and 6 `Pitch`
{u32 token, f32 pitch, i64 fadeNs}. Since 0.2.0-dev.33.37, message 7 `Music` carries a u32 token, f32 volume, i64
fade-out, fade-in and timeout in nanoseconds, then the mod ID and reason as strings. A negative timeout releases the
hold. Tokens have bit 31
set. 4, 5 and 6 were added without a channel version change: a client from before 0.2.0-dev.33.28 drops a message id it does not
know and plays on as before (its sound keeps its volume and place), and a server from before 0.2.0-dev.33.28 never sends them. A
client applies them only to a sound it got from that server, while it is live.

### Entity ids (server → client)
What holds for the mapping:
- **On a host** the client world and the server world use the same entity ids (EMF; Kiln's local-player id works in
  both, docs/re/client.md). Server-side `PlayOn` there follows the same id directly.
- **On a client joined to a remote server** the ids are not proven equal (the client exe has an `[ecs%c] Entity id %k
  already exists` check on creation, which suggests replicated entities keep the server's ids, but no run confirms
  it). So `PlayOn` relays the id **and** the entity's position; the client follows its entity of that id only when it
  stands within 10 m of the sent position (`KILN_AUDIO_VERIFY`), else it plays at the position without following
  and logs `entity N is X m from the expected position ... (ids differ on this client)`. A joined session's log
  answers the question (client checklist item C9). Relayed voice-over lines play at the speaker's position on remote
  clients (no speaker entity).
- **A body in fast flight** (since 0.2.0-dev.33.31). From 20 m/s (by the entity's `Velocity` on the server, counted
  up to 100) a client allows 10 m plus half a second of travel between its entity and the sent position, and a sound
  that doesn't loop, played with `PlayOn`, also goes to the clients within its radius plus four seconds of travel (260 m
  for 60 m at 50 m/s). Slower and standing bodies are as before. An older client allows 10 m.

### Voice-over and narration
- `Voiceover.Play(line, speaker)` uses the game's dialogue channel (`VoiceoverRequest` + the manager's own update):
  A voice-over needs a client world (the manager's update runs there). Asked for in a hosted world before the host's client is in, it times out after 10 s with `voice-over ... FAILED: timed out`: nobody is there to hear it. audio-test's relay check asked that at `ServerStartedEvent` and logged this once per hosted world; it now waits for the host's client.
  one line at a time (it replaces the current one, also the game's), the player's **voice-over language** and voice-
  over volume. With a speaker (client-world entity) the game keeps the line at that entity; without, at a given
  position or at the player (+1.5 m, the game's fallback).
- `Voiceover.Narrate(line)` pushes the line into the lore queue like a lore reading (`LoreVoiceover` scene; music and
  game sounds duck; the player's lore auto-play mode applies: play now, queue, or never → `Refused`).
- **Languages.** The game picks `languages[slot]`: En_Us 0, De_De 1, Fr_Fr 2, Es_Es 3, Zh_Cn 4, every other voice
  language → English. **Kiln does no fallback**: an empty slot is silence (`Silent`), exactly what the mod's cooked
  data says (its recipe's `"fallback"` fills slots at cook time). kiln.audio reads the line's VoiceoverResource
  through kiln.assets before playing and logs `no take for voice language id N (slot de): silent, as the cooked data
  says`.
- Narration of an empty slot is not queued (the game would keep such an entry at the head of its lore queue forever:
  its update pops the head only when a non-zero instance ends, `docs/re/audio.md` addendum below), nor of a line that
  is neither Kiln's nor the game's (`NotFound`). A line whose cue is neither a mod's nor the game's is `NotFound` too, in
  both calls: the game would never end it.
- **Subtitles**: `subtitle` (a `UiText`) or the cooked `subtitles` (text per language), drawn at the bottom of the
  screen (Kiln HUD) while the line plays and at least for its cooked duration (also when the line is silent, so a
  player without that voice language still reads it). The game's own lore UI may show the narration's name and
  description loca tags (`nameLoca`, `descriptionLoca`).
- `Voiceover.Stop` stops Kiln's dialogue line; `Sound.Stop(handle)` on a narration stops it when it is the playing head
  of the queue. A queued one reads `Stopped` at once and is stopped, without the fade, when it gets there. The game keeps
  one entry for a line, however many handles narrate it: a mod's stop ends the line for every handle the mod has of it by
  then, and when several mods narrate the same line, it sounds until the last of them has stopped it.
- A line asked for right after a stop, or just as the last one runs out, starts one frame later: the game's manager drops
  a line it is given in the frame in which it notices that another has ended. A dialogue line stopped while its data still
  loads is withdrawn and never heard.
- **The Gate** (registry `localAudio`, client-owned): `LocalAudio.PlayVoiceover(key, line, speaker, at)` and
  `LocalAudio.NarrateVoiceover(key, line, nameLoca, descriptionLoca)` build the `voiceover` and `narrate` requests. The
  client's turn answers them with kiln.audio's `voiceover_play` and `narrate`, the calls `Voiceover.Play` and `Narrate`
  make, under the calling mod. The receipt is the line's handle (`sound`), owned by that mod as an old call's handle is:
  `localAudio.stop`, `Sound.Stop` and the mod's unloading stop it. When the service takes no line (the feature off on
  this build, the mod unloading, 4096 sounds and lines live) the request is refused with that reason. The Gate request
  plays the line only. HUD subtitles (`Subtitles`) and ending a line at its cooked length (`Lengths`) are what the C#
  `Voiceover.Play` and `Narrate` add on top, in Kiln.Audio. A request without `line` (the key-only `Voiceover(key)` and
  `Narrate(key)` send none) is refused `gate:range`. Both actions are enabled. Playback through the Gate still needs a game test.

### Cooked index
`<mod>/assets/cooked/audio.json` (written by tools/soundcook):
names → final GUIDs, cue properties (`playScene`, loop, distances, since 1.0 `pitch` and `pitchRandomness`), voice-over languages (`null` = empty slot),
subtitles, durations. `Sound.Describe(cue)` / `Voiceover.Describe(line)` return what the cook wrote. Without the file
names map to UUIDv5(`guidNamespace` of `assets/cook.json`, `"cue:<name>"` / `"voiceover:<name>"`), the cook's rule
(checked against Python's `uuid.uuid5`).

## The game's vibration sounds (`Audio.OnGamepadVibration`, since 0.2.0-dev.32.37, mod API 0.2.56)
Enshrouded's controller vibration is driven by sounds. A sound container with `gamepadVibration` on also plays its sound
(or the clip of its `extraRumble` entry) on a "gamepad vibration" output, for a controller that takes audio as haptics.
In client 27234833, 412 of the client's 7,019 sound containers have `gamepadVibration` on and 3 have an `extraRumble`
clip. The PC game never creates that output, so nothing vibrates on PC (kiln#251, evidence in
[docs/re/pad-rumble.md](../../re/pad-rumble.md)). kiln.audio reports each such sound at the moment the game decides to
send it to the vibration output (on PC too), so a mod can follow it:
```csharp
using var hits = Audio.OnGamepadVibration(e =>
{
    // e.Intensity: the container's vibration intensity (1 for most, up to 10)
    var s = Math.Clamp(0.5f * e.Intensity, 0f, 1f);
    PadRumble.Play(e.Controller, low: s, high: s / 2, e.Duration > TimeSpan.Zero ? e.Duration : TimeSpan.FromMilliseconds(150), fade: true);
});
if (!Audio.GamepadVibrationAvailable) Log.Info("this Kiln or game build does not report the game's vibration sounds");
```
- **The event.** `GamepadVibrationEvent(Sound, DisplayName, Intensity, Duration, Positional, Position, MinDistance,
  MaxDistance, ExtraRumble, Controller, Listener)`: `Sound` is the sound resource played as vibration (the container's sound, or its
  extra-rumble clip when `ExtraRumble`); `DisplayName` the clip's name in the game's data, else the GUID's text (never
  null); `Duration` the clip's length, `TimeSpan.Zero` when not known (the clip was not loaded); a `Positional` sound plays
  at `Position` (metres) with the container's `MinDistance` (full volume) and `MaxDistance` (silent); `Controller` is
  `PadRumble.ActiveController`, the controller the player last moved: pass it to `PadRumble.Play`
  ([ui.md](../ui.md#controller-rumble-padrumble-since-020-dev3237-mod-api-0256)); `Listener` is the local player's
  position at the client world's last step (hosting or joined; null in the menu or before the player spawned), so a
  handler on any thread has the sound's distance from the player. The event names no container GUID and no emitter
  entity: the game's call has neither at that point (docs/re/pad-rumble.md); match `Position` against nearby entities
  when the source matters.
- **When.** Only sounds the game plays for this client's player reach it (the game's own choice: the container's
  `gamepadVibration` and the play's "for the local pad" flag). The handler runs on the thread the game starts the sound
  on (expected to be its main thread; kiln.audio's status_json `vibration.offMain` counts calls elsewhere) inside the
  game's sound call, before the sound plays: decide at once (no waiting, no game calls; `PadRumble.Play` is fine, it
  never waits for the controller).
- **Handlers.** Each handler runs as its mod; an exception it throws is logged once and the handler stays. Dispose the
  result to stop; a mod's handlers end when it unloads, also one added on a thread of its own (a task, a timer). Kiln
  keeps one native subscription while there is a handler (kiln.audio hooks the game's vibration site only then).
- **Where.** `Audio.GamepadVibrationAvailable` is true on a game client whose Kiln has kiln.audio's vibration report
  (0.2.0-dev.32.37 or later) and found the game's vibration site on this build (feature `audio.vibration`). Elsewhere a
  handler is kept but never called. Any thread.

### The player's "Controller rumble" setting
**Controller rumble** in Settings > Kiln (`ui.rumble` in kiln.json) starts off. While it is on, Kiln turns the first
request from each sound container into a short pulse on the controller the player last moved. Each repeat restarts
that container's quiet period without extending the pulse. Other containers can still vibrate immediately, even if
they use the same clip. Mods still receive every `Audio.OnGamepadVibration` event and control their own `PadRumble` effects.

- **Rumble repeat delay** (`ui.rumble_quiet_ms`) sets the required gap since the last request. It defaults to 300 ms.
  The picker offers 50 to 1,000 ms. The file accepts whole milliseconds with a minimum of 50. Changes apply immediately.
- **Rumble strength** (`ui.rumble_strength`) offers 25% to 200% in the picker and 0 to 2 in the file.
  Kiln multiplies the container's `Intensity` by this strength and by distance attenuation. A positional sound has
  full strength inside `MinDistance` of `Listener`, falling linearly to zero at `MaxDistance`. Other sounds and
  requests without a known listener have full strength.
- The low and high motors get 60% and 35% of this value respectively, clamped to 0–1. At 100% strength a sound of
  intensity 1, which most have, gives 0.6 and 0.35; the low motor is full from about 1.7 and the high one from about 2.9.
  A lower strength leaves more room between the heaviest sounds. Kiln skips pulses when
  both values are below 0.02 (out-of-range or below-floor requests do not start or extend a container's repeat delay).
  Pulses fade over the clip length clamped to 150–250 ms, or 200 ms for an unknown length.
  Each accepted effect writes a debug line containing `rumble pulse` (container token, clip, intensity, motor levels,
  and duration) to kiln.log.

`PadRumble.GameRumble` reads the switch. Turning it off releases Kiln's handler and clears its repeat history.
Older builds of the native audio service supply only the clip identity. With those builds, the delay applies per clip.

## The sounds the game starts (`Audio.OnGameSound`, since 0.2.0-dev.33.28)
`Audio.OnGameSound(handler)` calls a mod for every sound the game itself is about to start on this client, before it
starts: footsteps and hooves, hits, what an animation plays, the interface, music. Sounds Kiln and mods play through
`Sound` are not in it. The handler reads which cue, whose sound it is and where, and may change `Volume` for that one
sound:

```csharp
// client code: the hooves of one creature at a third of their volume, its other sounds as they are
var listening = Audio.OnGameSound(e =>
{
    if (e.Entity == horse && hooves.Contains(e.Sound)) e.Volume *= 0.3f;   // 0 silences it
});
```

| `GameSoundEvent` | |
|---|---|
| `Sound` | the cue (SoundContainerResource). `DisplayName` is its GUID as text |
| `Entity` | whose sound it is (client-world id, as `Sound.PlayOn` takes it): the entity the game names as its source, else the one the sound is attached to; `None` when it names none |
| `AttachedTo` | the entity the sound moves with; `None` for a sound played at a place |
| `FromAnimation` | it comes from an animation's notifier event (a clip's or an action's) |
| `Scene`, `Position` | the game's sound scene; where it starts, in metres (null for a sound with no place) |
| `Volume` | in and out: how loud it is about to start. Down to 0 (silent), up to 1, or to what the game asked when that is more; a value that is not a finite number is ignored |

- **To find a creature's sounds**, log `e.Sound`, `e.Entity` and `e.FromAnimation` while it moves, then match those cues.
- **Stopping a sound** here is `Volume = 0`: the game still counts it as started (a start that fails is tried again every
  frame, so Kiln never makes it fail). A loop silenced this way stays silent until it ends.
- **Several handlers** (of one mod or of many) get the same event one after another, in the order they were added; each
  reads the volume the one before left. Multiply it (`e.Volume *= 0.3f`) to keep the others' change; a plain number
  replaces it.
- **Who hears the change.** Each client starts its own sounds, so every player who should hear the difference needs the
  mod, and needs to know which entity it is.
- **The handler** runs on the thread the game starts the sound on, inside its call: decide at once, from values you
  already hold (no waiting, no game calls). It ends with `Dispose` or with the mod. kiln.audio hooks the game only while
  some handler is there.
- **Where.** `Audio.GameSoundsAvailable` is true on a game client whose Kiln and game build have it (feature
  `audio.game_sounds`). On a dedicated server nothing is reported.
- **No entity.** Sounds that a VFX's own particles make, and voice-over lines, are reported without one.
- **Limit.** If the game changes the volume of a sound's whole group while it plays, the sound goes back to the game's
  volume.

### Hooves that follow the speed, with dust
A horse's hoof sounds come from its clip. The handler sets each one's volume from a speed the mod already holds and
notes where it was; the mod's next client frame takes the notes and starts its own dust there, with its own numbers and
the colour of the ground:

```csharp
// client code. horses: your horses and how fast each goes (0..1), which your mod keeps up to date; hooves: the cues of
// their clips; dust: your own effect (a VfxBlock); ground: the colour your mod holds for what they walk on
var steps = new System.Collections.Concurrent.ConcurrentQueue<(EntityId Horse, WorldPosition At)>();

var hoofSounds = Audio.OnGameSound(e =>
{
    if (!horses.TryGetValue(e.Entity, out var speed) || !hooves.Contains(e.Sound)) return;
    e.Volume *= 0.25f + 0.75f * speed;                              // the clip has the loudest step
    if (e.Position is { } at) steps.Enqueue((e.Entity, at));        // only noted: no game calls in here
});

var hoofDust = Events.On<RenderFrameEvent>(_ =>
{
    while (steps.TryDequeue(out var step))
    {
        var speed = horses.GetValueOrDefault(step.Horse);
        Vfx.PlayAt(dust, step.At, parameters: new VfxParams().Set("color", ground).Set("count", 0.5f + 1.5f * speed));
    }
});
```

- **Why the dust is not started in the handler:** the handler runs inside the game's own sound call, where it makes no
  game calls. It only adds to a list, and a queue because the frame may run on another thread.
- **Volume.** A handler can turn a sound down as far as silence, but up only as far as 1 (or what the game asked, when
  that is more). So give the clip the loudest step and turn it down.
- **Who hears and sees it.** Every client starts its own sounds and its own `PlayAt`, so every player who should hear
  the steps and see the dust needs the mod.
- **The ground's colour** is the mod's own. `Queries.GroundBelow`, which names what is under a point, is server code: the
  server part reads it on its tick and sends the client what it found.

## Give the game's music room to fade

Since mod API 0.2.80 (0.2.0-dev.33.37). On a client, keep a hold for as long as your music plays. Here `fight` is the task that ends with the fight.

```csharp
using var quiet = Audio.HoldGameMusic(0, TimeSpan.FromMilliseconds(300),
    TimeSpan.FromSeconds(1), timeout: TimeSpan.FromMinutes(5), reason: "boss fight");
var music = Audio.GameMusic;
foreach (var track in music.Tracks)
    Context.Log.Info($"{track.DisplayName} has played for {track.Age}");
await fight; // disposal also runs if this task fails
```

- Volume is a multiplier from 0 to 1. At zero the track keeps advancing. The quietest hold wins, including
  when the game changes tracks. The player's slider and the game's own fades still apply. Kiln never writes the slider.
- Dispose to give it back. A timeout, a fault in the mod's callback, unload or reload also gives it back.
  Leaving a world ends the hold unless you pass `throughMenu: true`. Fades use elapsed time and step on client frames.
- `Audio.GameMusic.Held`, `Holders` and `Volume` tell you who asked, why, until when and the current multiplier.
  `Tracks` comes from the last mixer snapshot, at most a tenth of a second old while somebody reads it. The first
  read can be empty, also one after five seconds without any. Read again a few frames later.
  A track can be a direct clip with no cue. Its display name falls back to its clip ID.
- Kiln looks for resource voices on the game's Music bus, including boss and menu tracks routed there.
  It excludes Kiln starts and their voice IDs, including `Sound.PlayMusic`, relayed sounds and a mod playing a
  game cue on Music. It skips mod-created resources and streams without a resource. The instrument sampler,
  ambience, speech and effects have separate paths. Music routed elsewhere is out of reach. An override of a
  game resource under its original ID still counts as that game track.
- On a server tick, `Audio.HoldGameMusicFor(player, ...)` sends a request to that player only. Dispose the
  returned handle to release it. The host handles its own player locally. A disconnect ends the request.
  The optional `kiln:audio` message 7 carries no acknowledgement. A 33.x client ignores it and a 33.x server
  sends none. A dedicated server has no local mixer. Local calls on a missing or older service throw
  `KilnUnavailableException`.

### Start layers together

Since mod API 0.2.80 (0.2.0-dev.33.37). See the [three-layer fight](../modding/sounds.md#give-a-fight-three-layers). `Audio.PlayGroup` submits
the list in order. Each `SoundLayer` takes a cue and volume, an optional scene, position (`At`) or entity
(`Entity`). With both, the position is the fallback. A layer in 2D takes the scene your cook wrote for the cue, else
Ui, like `Sound.Play2D`. One with a place or entity takes Game. Say Music to follow the music slider. The group uses
no exclusive music slot.

Kiln keeps the voices at their first sample until the mixer admits every layer and each take is ready.
The default wait is two seconds. A zero wait fails on a still-loading take at the first mixer check.
A missing cue, a refused voice or an expired wait cancels the other layers. Check `group.Failure` after
`group.State` leaves Pending for the handle and reason. Use `Sound.Info`, `Sound.SetVolume` and `Sound.SetPosition` on
individual handles in `group.Layers`, also while the group still waits. Stopping one layer before the start cancels
the group, afterwards it ends that layer only. `group.Stop()` or disposal stops them all at once,
`group.Stop(TimeSpan.FromSeconds(2))` fades them out. Leaving the world stops every group, also one in 2D. The
ordinary finished-handle history lasts at least a minute. Keep each cue to a single simultaneous voice. The observed scene budgets are eight
voices for Music, 128 each for Ui, Game and Ambience, and two for LoreVoiceover. The game shares these
with its own sounds. Kiln warns when a list exceeds those counts and lets the game decide.

`Audio.Preload(cue)` retains a cue's direct takes. You can call it as your mod loads. Its `State` is Loading (also
before the game has a sound system, and on a PC without a sound device), Loaded or Missing. Keep it alive until you
start playback. When you dispose it or the mod unloads, the game can evict the data on the first
cache update after the last reference goes away. Nested containers can report Missing.

The offline tests check the shared start decision. Nobody has listened to this feature on a running client yet.
A common first sample does not correct delays in the files or later differences in playback speed.

## C (native plugins)
`kiln_audio.h`: `status`, `play(owner, KilnAudioPlay*)` (flags `AT`, `FOLLOW`, `VERIFY`, `MUSIC_SLOT`), `stop`,
`set_volume`, `set_position`, `state`, `info` (`KilnSoundInfo`), `stop_owner`, `voiceover_play(owner, vo, speaker,
pos)`, `voiceover_stop`, `narrate(owner, vo, name_loca, desc_loca)`, `status_json`, and appended since
0.2.0-dev.33.28 (check `header.size`) `volume`, `set_pitch(sound, pitch, fade_ns)` and `pitch(sound, &out)` (0: none
set). Any thread. The service cannot see
`owner_revoke`: call `stop_owner` yourself.

The sounds the game starts (0.2.0-dev.33.28, appended): `subscribe_game_sound(owner, fn, user, &handle)` and
`unsubscribe_game_sound(handle)`, with the same rules as the vibration slots below (NULL, NULL only asks).
`fn(KilnAudioGameSound*, user)` (64 bytes): `flags` (`KILN_AUDIO_GAME_SOUND_POSITIONAL`, `ANIMATION`), `cue[16]`, `scene`
(`KILN_AUDIO_SCENE_*` or `KILN_AUDIO_NO_SCENE`), `entity`, `attached`, `volume` (the one member to write), `position`.

The game's vibration sounds (0.2.0-dev.32.37, mod API 0.2.56; appended slots, check `header.size` against the end of each):
`subscribe_vibration(owner, fn, user, &handle)` calls `fn(const KilnAudioVibration*, user)` for every sound the game sends
to the vibration output from then on, on the thread the game starts the sound on (expected: its main thread) inside its
sound call (decide at once, no game calls; kiln.ui.input's `rumble_play` is fine). `subscribe_vibration(owner, NULL,
NULL, NULL)` only asks: `KILN_OK` where it is available, nothing subscribed or hooked. `KilnAudioVibration` (160 bytes):
`flags` (`KILN_AUDIO_VIBRATION_POSITIONAL`, `EXTRA_RUMBLE`, `DURATION`, `LISTENER`), `sound[16]` (the resource GUID, game
byte order), `intensity`, `min_distance`, `max_distance`, `duration_ns` (0 when not known), `position` (`KilnVec3`,
metres), `name[64]` (the clip's name, UTF-8, may be empty), `listener` (`KilnVec3`: the local player at the client
world's last step, with `LISTENER`; kiln.audio's client-step drain publishes it without a lock). Kiln uses `reserved0`
for a temporary sound-container token. Older builds leave it zero. Consumers should ignore it. A subscription of a
revoked owner ends at the next event or client step, and the hook goes when nobody is left. `KILN_ERR_UNAVAILABLE`: this build's vibration site was not found (feature `audio.vibration` off);
`KILN_ERR_REVOKED`: the owner retired (its subscriptions end with it). `unsubscribe_vibration(handle)` ends one; `KILN_OK`
means a call in flight has ended. kiln.audio hooks the game only while someone listens. Any thread.

## How it works
| Piece | Game function (client 26430625 RVA) | Kiln |
|---|---|---|
| capture | `SoundScenesInit` `0x845e10(table, SoundSystem*, reverb)`, once at start-up | post-hook: SoundSystem*, scene ids [7], listener ids [7]; log `audio: sound system 0x…, scenes music=… ui=… game=…` |
| play | `SoundStart` `0x106ee50(sys, 0, scene, &guid, &PlayParams)` → instance (0 = failed) | called from the drain past the probe (`call_downstream` below priority 0), so Kiln's own calls are not counted |
| probe | the same, a kiln.hooks raw link (`audio/SoundStart`) | counts the game's own calls per thread for 30 s from the game's first sound, then unsubscribes (no per-sound cost after); `KILN_AUDIO_PROBE=0` turns it off, any other value keeps it all session; first call per thread and a 30 s summary in kiln.log |
| game sounds (only while subscribed) | the FX sound functions `0x2a3000` (at a place) and `0x2a3240` (on an entity), the update `handle_notifier_events` `0x310730`, `vfx/FxStart`, `SoundStart` (client 27410447) | entity noted at the FX sound functions, kept per FX entry for a retried start; record built and volume written back at `SoundStart`; `status_json` `gameSounds` counts heard, named, from animations |
| stop / volume / position / alive | `0x106fc50`, `0x1069c10`, `0x1069ba0`, `0x105e8e0` (= the instance lookup `0x105b580` is non-null) | per handle in the drain |
| follow | core `GetEntityTransform(clientWorld, id)` in the client-world Pre | `SoundSetPosition` when it moved |
| dialogue voice-over | `VoiceoverUpdate` `0x1233520(mgr)` (every frame in game, main thread); `VoiceoverRequest` `0x1232500`, `VoiceoverSetPosition` `0x1233420` | requests run in a pre-hook with the manager the game passes (no stored pointer); the post-hook reads +pending/+playing/+instance |
| narration | `VoiceoverLorePush` `0x1232570(mgr, &vo, nameLoca, descLoca, u16 version)` (what the `LoreVoiceover` program calls) | in the same pre-hook; post-hook scans the lore queue (16 × 0x48 at mgr+0x60, count mgr+0x4e0) |

The patterns match client 26430625 and the previous client 26404966 unchanged (`sigdb_check.py`); every manager
offset is captured, cross-checked by a second capture where the code has one (`vo.sys` 4 captures, `vo.volume` 2,
`vo.language` 2; `SoundIsPlaying`, `SoundStop`, `SoundSetVolume`, `SoundStart` also captured from their callers).

### RE addendum (to docs/re/audio.md)
- `PlayParams` → instance: +0x00 → inst+0x40, xyz → inst+0x60, volume → inst+0x4c; instance ids are index (20 bits) +
  generation (12 bits), checked by `0x105b580`.
- Voice-over manager: `+0x58` "start pending" is set by `VoiceoverRequest` and cleared at the end of the manager's
  frame function `0x12339b0` (which calls `VoiceoverUpdate` then the lore update `0x1233660`); a request for the
  line already pending is ignored. A line whose resource is not loaded yet is retried every frame. After the line
  ends, `VoiceoverUpdate` clears the pending GUID.
- The program `0x460545` moves the dialogue line to the speaker's transform every frame (`0x1232440` = `mgr+0x4c`).
- Lore queue: entries {GUID, …, +0x10 resource handle, +0x14 instance, +0x18 playing, +0x30 duration ns}; the head
  plays in scene `mgr+0x1c` (LoreVoiceover) with volume `mgr+0x704` (0 while a dialogue line plays), PlayParams
  `+0x24 = 1`. The head is popped (`0x1232210`) when its non-zero instance stops; an empty language slot leaves
  instance 0 with playing set, so that entry would stay at the head. `LorePush` inserts at the front in mode 0, appends
  in mode 1 (max 16), drops otherwise (`mgr+0x724`, the auto-play setting [hyp: Immediately/Queue/Never]), and keeps
  a 16-entry history at `mgr+0x4e8`.
- The `LoreVoiceover` event (40 B) is {+8 voiceover, +24 playerEntityId, +28 name, +32 description}; the program
  `0x30dd70` pushes its events and the `LoreVoiceoverState` singleton's line.

## Verification
### Offline (done)
- `sigdb_check.py sigdb/symbols/client.json` on client 26430625 (`5d9ef2f1…`): all 15 audio symbols, 2 captured
  symbols and 17 constants resolve, features `audio.play`, `audio.voiceover`, `audio.narration` on; the same on the
  previous client 26404966.
- Struct sizes C = C# (72 / 88 / 144 / 104 B, `static_assert` + a scratch check); UUIDv5 equals Python's.
- audio-test's fixtures (`fixtures/make_tones.py`, tools/kfc): every SoundResource / SoundContainerResource /
  VoiceoverResource re-encodes byte for byte, `streamedData.hash` at +24, decoded tone SNR 72 dB.

### Lab (dedicated server)
```
[service:kiln-audio.dll] audio: not a game client (the dedicated server has no sound system): kiln.audio unavailable here; ...
[kiln] net: channel kiln:audio v1 open (id 4, kiln)
[kiln] audio: Kiln.Audio up: no kiln.audio (server: relay only), relay channel kiln:audio v1 open
audio-test: PASS dedicated server: Sound.Available (False) is true exactly when a Kiln client has kiln:audio (0)
audio-test: PASS server-side PlayAt returns a remote handle: remote#1
audio-test: PASS dedicated server: Sound.Available (True) is true exactly when a Kiln client has kiln:audio (1)
```
A fake Kiln client on the lab transport (kiln.net `labPort`, nettest's frames) with `kiln:audio` v1 received, after
`/audiotest server` from the console folder: `VoiceMsg kind 1 line 7412911f-… (58 B)`, `PlayMsg kind 3 scene 0 cue
0d4407e8-… vol 0.30 token 0x80000006 (62 B)`, `StopMsg token 0x80000006 fade 200000000 ns (12 B)`. PlayAt goes to
peers near the position, so a lab peer without a player gets none (as designed). 0 `[E` lines; SoundSample 52 PASS.

### Client, passive
kiln-audio.dll ran in a real client (26430625, LOCAL world1.ksd hosted, no audio mod loaded), 0 warnings or errors:
```
audio: kiln.audio v1 ready (play, voice-over, narration, SoundStart probe); waiting for the game's sound system
audio: drains after every UI frame (kiln.ui.tick) and before every client-world step
audio: sound system 0x10022dbf338, scenes music=65536 ui=65537 game=65541 ambience=65542 character=65540 voicechat=65539 lore=65538; listeners 65536 65537 65538 65539 65540 65541 65542
audio: main-thread drain runs on thread 400 (UI frames)
audio: the game calls SoundStart on thread 400 (main thread) (scene 65537)
audio: the game's SoundStart calls in the first 30+ s: 4, 0 not on the main thread; threads {400 (main): 4}
tick: client world 0x3003c83ab00 started (session 1, thread 400)
audio: voice-over manager 0x3004eea5be0 running (thread 400): voice language id 1 (slot en), voice scene 65541, lore scene 65538, lore mode 1
```
So: the boot hook captures the system and scenes (ids are 0x10000 + creation order: Music, Ui, Lore, Voicechat,
Character, Game, Ambience); UI frames, client-world steps, the voice-over manager and every SoundStart the game made
in that session ran on the main thread (no other thread was ever logged); the manager's dialogue scene is the Game
scene and its lore scene the LoreVoiceover scene; the lore mode was 1 (queue).

### Client: manual test
Deploy, play and listen; every check is also a kiln.log line, so nothing needs recording.
A suite's caption shows only on the kind of screen it belongs to (world suites during play, menu suites in the main menu) and goes when the suite ends, also when it throws. audio-test runs **compact** suites by itself (volume at most 0.4, about 2 s per sound) and shows an orange caption at
the top of the screen naming what should be heard; the main-menu and pause-menu entry **Kiln audio tour** replays them
at full length.

Deploy:
```sh
export KILN_OUT=<build dir>
mods/tests/audio-test/build.sh                 # the test mod + its own tones (reads a copy of the client exe's reflection)
dotnet build mods/samples/SoundSample/SoundSample.csproj -c Release -o $KILN_OUT/mods/soundsample --artifacts-path $KILN_OUT/dotnet
#   (SoundSample's assets/cooked/ must exist: else KILN_OUT=… EXE=<exe copy> mods/samples/SoundSample/build-assets.sh first)
tools/client/client.sh backup-saves
tools/client/client.sh deploy --real --policy any --mod $KILN_OUT/mods/audio-test --mod $KILN_OUT/mods/soundsample
```
The deploy builds kiln-audio.dll / Kiln.Audio.dll with the tree and composes `client.d/audio.json`.

| # | Where | What you hear | kiln.log |
|---|---|---|---|
| H1 | boot | nothing | `audio: kiln.audio v1 ready (play, voice-over, narration, SoundStart probe)`, `audio: sound system 0x…, scenes music=… ui=… game=…` |
| H2 | main menu, right after it appears (caption) | a short high blip, 0.4 s, both ears: 1661 Hz (SoundSample's replacement of the game's dialog-confirm click) | `audio: #1 play b096387a-… scene ui … (main)`, `audio-test: PASS vanilla UI confirm from OnLoad (main thread): pending -> playing -> finished` |
| H3 | menu, ~1.5 s later | a short beep 1320 Hz, 0.3 s, both ears | `PASS fixture ui_beep (1320 Hz, kiln.assets cue) from a thread-pool thread` |
| H4 | menu, ~1.5 s later | a 997 Hz chime, 0.5 s, both ears | `PASS SoundSample ui_chime (997 Hz)` |
| H5 | menu | a soft two-note chord (C4+E4, 262+330 Hz) fading in over 1 s, steady ~3.5 s (it loops every 3 s: no gap should be heard), getting quieter, a short re-start, about 1 s more, fading out | `PASS PlayMusic … is playing`, `PASS a second PlayMusic replaces the first`, `PASS the track ended as Stopped` |
| H6 | menu | nothing (an unknown cue) | `audio: #N sound ... FAILED: no such cue or voice-over line ...`, `PASS an unknown cue fails soft` |
| H7 | Play → **LOCAL** tab → slot 1 → host offline; stand still | 8 s after spawning the captions start | `saves: world loaded: slot 0x0002 (world1.ksd)`, `audio: voice-over manager 0x… running`, `audio-test: INFO client world session 1: local player 1; the world suite starts in 8 s` |
| H8 | in game | a 330 Hz tone pulsing twice a second, centred on the player (equal in both ears, it moves with you if you walk), 2.5 s; then quieter and 5 m to the east (turn the camera: it moves between ears); stops | `PASS PlayOn(local player 1) plays`, `PASS it follows the entity`, `PASS SetVolume + SetPosition apply`, `PASS Stop ends the loop` |
| H9 | in game | an 880 Hz tone, 2 s, from 10 m east (louder in the ear facing east) | `PASS PlayAt at_tone (880 Hz, 2 s, streamed) 10 m east ...: pending -> playing -> finished` (a streamed take: `#N still playing ... past its cooked length (2000 ms): ended` when the game keeps its instance) |
| H10 | in game | the game's grasshopper chirping, 3 m north, 1.5 s | `PASS a vanilla loop (grasshoppers) plays 3 m north` |
| H11 | in game | voice-over language **English**: two 600 Hz beeps; **German**: three 700 Hz beeps; French/Spanish/Chinese: silence. Subtitle at the bottom: "[audio-test] two beeps (English)" / "drei Pieptöne (Deutsch)" | `audio: #N voice-over 7412911f-… requested: speaker 0, language slot en -> cue …`, `voice-over playing`, `PASS Voiceover.Play vo_line …` (silent case: `no take for voice language id N … silent, as the cooked data says`) |
| H12 | in game | a short male villager exclamation (the game's own voice line) | `PASS Voiceover.Play a vanilla villager line` |
| H13 | in game | English voice: three rising notes 450 / 500 / 550 Hz (2.4 s), music and world sounds dip while they play; other voice languages: silence. Subtitle "[audio-test] narration: three rising notes" | `audio: #N narration dc54029b-… pushed into the lore queue (mode 1 …)`, `narration at the head of the lore queue (playing)`, `PASS Voiceover.Narrate vo_narration` |
| H14 | in game | a game lore narration (English speech), about 2 s, then it fades out | `PASS a vanilla lore line narrates`, `PASS Stop ends the narration` |
| H15 | in game | the 330 Hz pulse again, very briefly (cut by StopAll) | `PASS StopAll on the main thread stops this mod's sounds: 1` |
| H16 | in game | the 330 Hz pulse from 4 m south, 1.5 s (a game loop cue replaced at run time; the game's own loop instead is also a valid outcome if it was loaded before) | `PASS Sound.Replace serves the fixture loop …`, `PASS the replaced cue plays 4 m south` |
| H17 | in game | nothing for ~10 s (an unknown voice-over line) | `PASS an unknown voice-over fails soft` |
| H18 | in game (log only) | – | `PASS the game's own SoundStart calls all ran on the main thread: N calls, 0 off it, 1 thread(s)` |
| S1 | in game, caption "SoundSample 1/9" | 997 Hz chime, 0.5 s | `PASS SoundSample ui_chime` |
| S2 | 2/9 | 1661 Hz blip, 0.4 s (the dialog-confirm override) | `PASS SoundSample dialog_confirm override` |
| S3 | 3/9 | from 8 m east: 440 Hz in the left channel and 660 Hz in the right channel of the source, 1.5 s (tour: 4 s; turn the camera and it pans) | `PASS SoundSample stereo_tone (streamed) plays` |
| S4 | 4/9 | three short blips from 5 m west at 1200, 1500 and 1800 Hz in random order, never the same twice in a row | `PASS SoundSample blip_3d #1..#3` |
| S5 | 5/9 | a steady 220 Hz hum on the player, 2.5 s (tour: 6 s): listen for a click when the 2 s loop restarts | `PASS SoundSample hum_loop plays on the player`, `… still loops` |
| S6 | 6/9 | a 2D swell of 330/331 Hz (a slow beat), 2 s (tour: 10 s, restarting at 8 s) | `PASS SoundSample ambience_loop plays in the Ambience scene` |
| S7 | 7/9 | a C major arpeggio fading in over 1 s, 2 s, fading out (tour: 12 s to its end) | `PASS SoundSample music_track plays in Kiln's music slot` |
| S8 | 8/9 | English voice: two 523 Hz beeps; German: three 784 Hz beeps; French/Spanish/Chinese: the English two beeps (the mod's fallback). Subtitle "Hello, traveller." / "Hallo, Reisender." | `PASS SoundSample greeting` |
| S9 | 9/9 | English voice: three 392 Hz notes (3.2 s), music dips; other voice languages: silence. Subtitle "Long ago, the Flame burned bright over Embervale." | `PASS SoundSample narration_intro` |
| H19 | Settings: voice-over language German, then Escape → **Kiln audio tour** | H11 three 700 Hz beeps, H13 silence (subtitle still shown), S8 three 784 Hz beeps, S9 silence | `language slot de`, `silent, as the cooked data says` |
| H20 | Settings: voice-over language French, tour again | H11 silence, S8 the English beeps | `language slot fr` |
| H21 | sliders: music to 0 → H5/S7 silent; voice-over volume to 0 → H11/S8 silent; then back | – | (states still PASS) |
| H22 | Escape → quit to the main menu, then Quit | no Kiln sound continues into the menu except music/UI ones, and no audio-test caption or subtitle stays on the menu; the game closes normally | `audio: client world stopping: Kiln's world sounds and voice-over lines end at the next frame`; each suite's own summary: `audio-test: INFO world suite done: summary: N PASS, 0 FAIL`. Leaving a world mid-suite: `audio-test: INFO world suite stopped: its world ended (the player left) (...)`. A game client doesn't unload its mods when the game quits, so `OnUnload: summary` shows only when the mod is unloaded (a dedicated server's stop, a reload) |

Directions: x is east, z north. "East" is to the right on the map; the 3D sounds pan as the camera turns.

Joined game: `/audiotest server` on a Kiln server with the client
near the player: the client's log line `entity N is X m from the expected position` (ids differ) or a following
sound (ids match) answers the remote entity-id question (C9).

## Limits
- Heard in a client: mods' takes of 1 s or less, and longer (streamed) ones since 0.2.0-dev.33.27. Up to 33.26 those were
  silent.
- A streamed take's end: Kiln knows it from the cooked length only, so a mod's streamed one-shot ends at most a margin
  after its length, and a take that starts late (its first read) can lose that much of its tail. The game's own streamed
  cues are judged by their instance.
- A pitched one-shot's end: the game plays a take at `pitch ± pitchRandomness` times its speed (`docs/re/audio.md` 3.4),
  so Kiln waits for the longest it can run: the cooked length divided by the lowest pitch, and never less than the cooked
  length. `durationMs` in `audio.json` is the length at pitch 1. A dedicated server gets no cues, so it takes the pitch
  from `audio.json`. A package cooked before 1.0 has none there: that server then counts a low-pitched relayed one-shot
  for its cooked length only, and does not stop its last part on the clients when the mod unloads. Cook the sounds again.
- Sounds played from a thread-pool thread have no owner mod (the calling mod is known on its own threads only): they don't
  stop when the mod unloads, and `StopAll` doesn't reach them.
- `Voiceover.Play` for a remote client's relayed line has no speaker entity (position only).
- Narration cannot be withdrawn while queued behind another line; Stop applies when it reaches the head.
- A streamed take's fade-in runs from its start on the clock (see Fades); `PlayParams` flag bits stay 0 (their meaning is [hyp]).
- Pitch: Kiln hands the game the pitch each frame while the sound lives (a loop's next take starts at the cue's own), so
  for up to a frame after a take starts it plays at the cue's pitch.
- `PlayLoopOn` on a server knows a client's distance by its player's position, twice a second. A client whose own world
  doesn't have the creature yet plays the loop where the creature was then and follows it once it is there, within 10 m
  of that place. When a client's game drops the creature while its player stays within one and a half times the radius,
  the loop ends there until the player has been farther away once: choose a radius in which the game shows the creature.
- The relay has no feedback: server handles cannot be observed; `VolumeOf` there reads the last volume sent, and a
  remote handle's position has no read on the server (`Info` is the client's).
- Without kiln.ui (no `kiln.ui.tick`) sounds start only in game (client steps).

## The contract (dev.27)

Kiln.Audio follows [the API contract](../modding/contract.md) as far as it applies: its calls never throw for a missing capability (they return
`SoundHandle.None`), so no member carries `[RequiresCapability]`.

- **Capabilities.** In the game client: `kiln.audio` and the sigdb features `audio.play`, `audio.voiceover`,
  `audio.narration`. On the server side nothing is played here; `audio.relay` (managed, session, refreshed every 25
  steps) says what `Sound.Available` and `Voiceover.Available` say there: available while a Kiln client with the
  `kiln:audio` channel is connected (or this host's own client can play), pending while the channel is open and
  nobody listens, unavailable without the channel (`needs kiln.net`), `wrong-side` in a client that only joined.
- **Threads.** Reads and sets (`IsPlaying`, `State`, `Info`, `Describe`, `Status`, `VolumeOf`, `PitchOf`, `SetVolume`, `SetPitch`, `SetPosition`) are `[AnyThread]`
  (kiln_audio.h: every function any thread). The play and stop calls carry no thread attribute: any thread in the
  game client, the tick thread on the server side, where they go through the relay. The analyzer rule KILN101 reads
  the code and still lists them as tick-thread calls.
