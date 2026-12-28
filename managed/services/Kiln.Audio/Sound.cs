// SPDX-License-Identifier: MIT
// Kiln.Audio: sounds and music from mods (Forge: SoundEvent registry + Level.playSound / SoundManager.play). Native:
// kiln.audio (native/core/abi/services/kiln_audio.h). Docs: docs/kiln/services/audio.md.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A cue: a SoundContainerResource GUID (takes, volume, loop, 3D distances), vanilla or a mod's.</summary>
/// <param name="Cue">The cue's resource GUID. <see cref="Guid.Empty"/> means no cue.</param>
public readonly record struct SoundId(Guid Cue)
{
    /// <summary>No cue (the default value). Playing it returns <see cref="SoundHandle.None"/>.</summary>
    public static readonly SoundId None = default;

    /// <summary>True when this is <see cref="None"/> (an empty GUID).</summary>
    public bool IsNone => Cue == Guid.Empty;

    /// <summary>Any cue by GUID (vanilla or modded).</summary>
    public static SoundId Of(Guid cue) => new(cue);

    /// <summary>Any cue by GUID text.</summary>
    public static SoundId Of(string cue) => new(Guid.Parse(cue));

    /// <summary>The calling mod's cue <paramref name="name"/> (its cook recipe's <c>cue</c> step): the GUID from
    /// <c>assets/cooked/audio.json</c>, else UUIDv5(the recipe's guidNamespace, "cue:" + name).</summary>
    public static SoundId Named(ModContext mod, string name)
    {
        ArgumentNullException.ThrowIfNull(mod);
        return new(CookIndex.For(mod.Info.Id, mod.Info.Directory).CueGuid(name));
    }

    /// <summary>Another loaded mod's cue (e.g. a sound pack's), by mod id and cue name.</summary>
    public static SoundId Named(string modId, string name) => new(AudioCore.IndexOf(modId).CueGuid(name));

    /// <summary>The cue's GUID as text.</summary>
    public override string ToString() => Cue.ToString();
}

/// <summary>A voice-over line: a VoiceoverResource GUID (one cue per voice language: en, de, fr, es, zh).</summary>
/// <param name="Value">The line's resource GUID. <see cref="Guid.Empty"/> means no line.</param>
public readonly record struct VoiceoverId(Guid Value)
{
    /// <summary>No line (the default value).</summary>
    public static readonly VoiceoverId None = default;

    /// <summary>True when this is <see cref="None"/> (an empty GUID).</summary>
    public bool IsNone => Value == Guid.Empty;

    /// <summary>Any voice-over line by GUID (the game's or a mod's).</summary>
    public static VoiceoverId Of(Guid line) => new(line);

    /// <summary>Any voice-over line by GUID text. Throws <see cref="FormatException"/> when the text is not a GUID.</summary>
    public static VoiceoverId Of(string line) => new(Guid.Parse(line));

    /// <summary>The calling mod's voice-over <paramref name="name"/> (its recipe's <c>voiceover</c> step).</summary>
    public static VoiceoverId Named(ModContext mod, string name)
    {
        ArgumentNullException.ThrowIfNull(mod);
        return new(CookIndex.For(mod.Info.Id, mod.Info.Directory).VoiceoverGuid(name));
    }

    /// <summary>Another loaded mod's voice-over line.</summary>
    public static VoiceoverId Named(string modId, string name) => new(AudioCore.IndexOf(modId).VoiceoverGuid(name));

    /// <summary>The line's GUID as text.</summary>
    public override string ToString() => Value.ToString();
}

/// <summary>The game's sound scenes (keen::SoundSceneType). Each has its own voices and the player's volume slider.</summary>
// kiln-game-value: not a game value: stable Kiln ids; SoundSceneNames maps keen::SoundSceneType by name at the native boundary.
public enum SoundScene : uint
{
    /// <summary>Music: Kiln's music slot (<see cref="Sound.PlayMusic"/>) plays here, on the player's music slider.</summary>
    Music = 0,
    /// <summary>Interface sounds, 2D with no position.</summary>
    Ui = 1,
    /// <summary>The world: positional sounds.</summary>
    Game = 2,
    /// <summary>Ambience beds.</summary>
    Ambience = 3,
    /// <summary>Lore narration (2 voices; ducks music and game sounds). Use <see cref="Voiceover.Narrate"/>.</summary>
    LoreVoiceover = 6,
}

/// <summary>Where a sound stands.</summary>
public enum SoundState
{
    /// <summary>Unknown or expired handle (finished handles are kept for at least 60 s).</summary>
    None = 0,
    /// <summary>Queued: starts on the game's main thread within a frame (FOLLOW waits for a client step).</summary>
    Pending = 1,
    /// <summary>The game's instance exists. Looping cues stay here until <see cref="Sound.Stop"/>; a one-shot of a mod's cooked
    /// audio leaves it at the latest a margin past its cooked length (stretched by a pitch below 1, the cue's or <see cref="Sound.SetPitch"/>'s).</summary>
    Playing = 2,
    /// <summary>Ended, stopped or silent (see <see cref="SoundInfo.Reason"/>).</summary>
    Stopped = 3,
    /// <summary>Never started, or never heard (see <see cref="SoundInfo.Reason"/>).</summary>
    Failed = 4,
}

/// <summary>Why a sound is <see cref="SoundState.Stopped"/> or <see cref="SoundState.Failed"/>.</summary>
public enum SoundEndReason
{
    /// <summary>No end reason yet: the sound is still pending or playing.</summary>
    None = 0,
    /// <summary>The sound ended by itself: a one-shot finished (or was ended at its cooked length).</summary>
    Finished = 1,
    /// <summary>The sound was stopped: <see cref="Sound.Stop"/>, <see cref="Sound.StopAll"/>, <see cref="Voiceover.Stop"/>, or its mod unloading.</summary>
    Stopped = 2,
    /// <summary>A sound that follows an entity ended because the entity disappeared (or the client world ended).</summary>
    EntityGone = 3,
    /// <summary>Failed: the game refused to start the sound (unknown cue, no data, voice limit, bad scene); or a mod's
    /// one-shot was ended at its cooked length and the game had never read its sound, so it was not heard.</summary>
    StartFailed = 4,
    /// <summary>Failed: the game's sound system was never captured, so nothing can play.</summary>
    NoSoundSystem = 5,
    /// <summary>The sound waited for the group deadline, or 10 s for a world, voice-over manager or resource.</summary>
    TimedOut = 6,
    /// <summary>Another line took the voice-over channel or the music slot.</summary>
    Replaced = 7,
    /// <summary>Voice-over: the line has no take for the player's voice language (the mod's cooked data).</summary>
    Silent = 8,
    /// <summary>The mixer refused a layer or the lore queue declined a narration.</summary>
    Refused = 9,
    /// <summary>The client world ended: Game and Ambience sounds, followed sounds and voice-over lines stop with it.</summary>
    WorldEnded = 10,
    /// <summary>No such cue or voice-over line: neither the game nor a loaded mod has a resource with that GUID.</summary>
    NotFound = 11,
    /// <summary>A server-relayed handle: no state comes back from clients.</summary>
    Remote = 100,
}

/// <summary>A playing (or finished) sound. Kiln's id: never reused, safe to keep.</summary>
/// <param name="Value">Kiln's id for the sound. 0 means no sound; a server-relayed handle has bit 31 set (see <see cref="IsRemote"/>).</param>
public readonly record struct SoundHandle(uint Value)
{
    /// <summary>No sound (the default value): what a call returns when nothing was started.</summary>
    public static readonly SoundHandle None = default;

    /// <summary>True when this is <see cref="None"/>.</summary>
    public bool IsNone => Value == 0;

    /// <summary>A server-side handle (the sound was relayed to Kiln clients).</summary>
    public bool IsRemote => (Value & AudioCore.RemoteBit) != 0;

    /// <summary>The handle as <c>#n</c>, or <c>remote#n</c> for a server-relayed handle.</summary>
    public override string ToString() => IsRemote ? $"remote#{Value & ~AudioCore.RemoteBit}" : $"#{Value}";
}

/// <summary>Details of a sound (client side).</summary>
/// <param name="Handle">The handle these details belong to.</param>
/// <param name="State">Where the sound stands: pending, playing, stopped or failed.</param>
/// <param name="Reason">Why the sound is <see cref="SoundState.Stopped"/> or <see cref="SoundState.Failed"/>. <see cref="SoundEndReason.None"/> while it is pending or playing.</param>
/// <param name="Scene">The sound scene the sound plays in.</param>
/// <param name="Instance">The game's own instance id behind the handle; 0 when the game has not started it yet.</param>
/// <param name="Thread">The id of the thread that made the game's start call (the game's main thread).</param>
/// <param name="Entity">The entity the sound was started on (<see cref="Sound.PlayOn"/>); <see cref="EntityId.None"/> for a sound without one.</param>
/// <param name="Following">True while the sound's position follows <see cref="Entity"/>. It is set once the sound has started on a matching entity, and cleared by <see cref="Sound.SetPosition"/>.</param>
/// <param name="Unmatched">True when the sound was asked to follow an entity but plays at its given position without following: the entity was not in the client world, or (a relayed sound) it was too far from the sent position.</param>
/// <param name="VoiceLanguage">For a voice-over line or narration: the voice language that was played (en, de, fr, es or zh). Null for other sounds.</param>
/// <param name="StartDelay">The time from the request until the game started the sound. Null until it has started.</param>
/// <param name="Played">How long the sound has played so far, or in total once it has ended. Null until it has started.</param>
/// <param name="Position">The last position set for the sound (<see cref="Sound.PlayAt"/>, <see cref="Sound.PlayOn"/>, <see cref="Sound.SetPosition"/>). Meaningful for a positional sound.</param>
public sealed record SoundInfo(
    SoundHandle Handle, SoundState State, SoundEndReason Reason, SoundScene Scene, uint Instance, int Thread,
    EntityId Entity, bool Following, bool Unmatched, string? VoiceLanguage, TimeSpan? StartDelay, TimeSpan? Played,
    WorldPosition Position);

/// <summary>kiln.audio's state (client side), from <see cref="Sound.Status"/>.</summary>
/// <param name="Available">The play feature (<c>audio.play</c>) is available.</param>
/// <param name="SoundSystem">The game's sound system and its scenes are captured, so sounds can play.</param>
/// <param name="Voiceover">Voice-over lines (<see cref="Voiceover.Play"/>, the <c>audio.voiceover</c> feature) are available.</param>
/// <param name="Narration">Narration (<see cref="Voiceover.Narrate"/>, the <c>audio.narration</c> feature) is available.</param>
/// <param name="VoiceoverManager">The game's voice-over manager is running (in a game world, not the menu).</param>
/// <param name="Frames">A main-thread drain is running, so queued calls start (a UI frame or a client-world step).</param>
/// <param name="MainThread">The id of the thread that runs the drains (the game's main thread).</param>
/// <param name="VoiceLanguageId">The game's language id of the player's voice-over setting; 0 when not seen yet.</param>
/// <param name="VoiceLanguage">The player's voice language as a short key: en, de, fr, es or zh. Empty when not seen yet.</param>
/// <param name="VoiceoverVolume">The voice-over volume the game's manager applies.</param>
/// <param name="LoreMode">The game's lore auto-play mode byte (believed: 0 play now, 1 queue, 2 and up never; this mapping is not confirmed in the game).</param>
/// <param name="LoreQueued">The number of entries in the game's lore queue.</param>
/// <param name="Live">The number of sounds that are pending or playing.</param>
/// <param name="Played">The number of Kiln sound starts that worked since boot.</param>
/// <param name="Failed">The number of Kiln sound starts that failed since boot.</param>
/// <param name="GameStarts">The number of start calls the game made itself (counted by the start probe: the first 30 seconds after the game's first sound, or all session with KILN_AUDIO_PROBE set; diagnostics).</param>
/// <param name="GameStartsOffMainThread">Of <paramref name="GameStarts"/>, the calls that were not on the main thread (diagnostics).</param>
/// <param name="GameThreads">The number of distinct threads the game's own start calls came from (diagnostics).</param>
/// <param name="Scenes">The game's scene ids, indexed by <see cref="SoundScene"/> (seven entries); 0 means a scene that was not captured.</param>
public sealed record AudioStatus(
    bool Available, bool SoundSystem, bool Voiceover, bool Narration, bool VoiceoverManager, bool Frames,
    int MainThread, uint VoiceLanguageId, string VoiceLanguage, float VoiceoverVolume, uint LoreMode, uint LoreQueued,
    uint Live, ulong Played, ulong Failed, ulong GameStarts, ulong GameStartsOffMainThread, uint GameThreads,
    IReadOnlyList<uint> Scenes);

/// <summary>
/// Play sounds and music: 2D (UI), at a world position, attached to an entity, or in Kiln's music slot.
/// </summary>
/// <remarks>
/// <para><b>Client</b> (the game client, any thread): the call returns a handle at once; the sound starts on the game's
/// main thread within a frame. <see cref="IsPlaying"/> is true from the call until a one-shot ends (or
/// <see cref="Stop"/>); a looping cue plays until stopped. Volumes are 0..1 and multiply the cue's own volume and the
/// player's volume slider for the scene.</para>
/// <para><b>Server</b> (dedicated server, or code on a hosting client's server-world tick thread): <see cref="PlayAt"/>,
/// <see cref="PlayOn"/>, <see cref="PlayFor"/>, <see cref="PlayMusic"/>, <see cref="Stop"/>, <see cref="SetVolume"/> and
/// <see cref="SetPosition"/> are relayed to Kiln clients over the channel <c>kiln:audio</c> (vanilla clients hear nothing
/// new); a host's own client plays them directly. The returned handle is <see cref="SoundHandle.IsRemote"/>: it can be
/// stopped, moved and given a new volume, and <see cref="VolumeOf"/> reads the last volume sent; its state is not observed.</para>
/// <para>A mod's sounds stop when it unloads. Cues of a mod come from its cooked audio (<c>tools/soundcook</c>,
/// <c>assets/assets.json</c>); see <see cref="SoundId.Named(ModContext, string)"/>.</para>
/// </remarks>
public static unsafe class Sound
{
    /// <summary>Client: kiln.audio runs and the game's sound system is captured (capabilities <c>kiln.audio</c>,
    /// <c>audio.play</c>). Server: at least one Kiln client has the relay channel (otherwise nobody would hear
    /// anything; capability <c>audio.relay</c>, which <see cref="Capabilities.Why"/> explains).</summary>
    public static bool Available => AudioCore.ServerSide ? AudioRelay.HasListeners : AudioCore.LocalAvailable;

    /// <summary>A sound without a position (UI style). <paramref name="scene"/> null: the cue's cooked default
    /// (playScene), else <see cref="SoundScene.Ui"/>.</summary>
    /// <seealso cref="VolumeOf"/>
    public static SoundHandle Play2D(SoundId cue, float volume = 1f, SoundScene? scene = null)
    {
        var s = scene ?? CookIndex.Cue(cue.Cue)?.DefaultScene ?? SoundScene.Ui;
        if (s == SoundScene.Game) s = SoundScene.Ui;  // a Game-scene sound without a position would sit at the origin
        if (AudioCore.ServerSide) return AudioRelay.Play(AudioRelay.KindAll2D, cue, s, default, EntityId.None, volume, 0, 0, EntityId.None);
        return AudioCore.PlayLocal(cue, s, 0, EntityId.None, default, volume, 0);
    }

    /// <summary>A positional sound at <paramref name="at"/> (Game scene). Server: relayed to Kiln clients within
    /// <paramref name="radius"/> metres (0 = the cue's max distance, else 60 m).</summary>
    /// <seealso cref="VolumeOf"/>
    /// <example><code>
    /// var boom = SoundId.Named(Context, "boom");   // a sound your mod ships
    /// Sound.PlayAt(boom, position, radius: 40);    // from the server: sent to players within 40 m
    /// </code></example>
    public static SoundHandle PlayAt(SoundId cue, WorldPosition at, float volume = 1f, float radius = 0)
    {
        if (AudioCore.ServerSide)
            return AudioRelay.Play(AudioRelay.KindAt, cue, SoundScene.Game, at, EntityId.None, volume, AudioCore.Radius(cue, radius), 0, EntityId.None);
        return AudioCore.PlayLocal(cue, SoundScene.Game, AudioNative.At, EntityId.None, at, volume, 0);
    }

    /// <summary>A positional sound that follows <paramref name="entity"/> (client: a client-world entity; on a host the
    /// ids equal the server's). It stops when the entity is gone. Server: relayed with the entity's id and position;
    /// a client follows its entity of the same id when that one is within 10 m of the sent position, else plays at the
    /// position (see docs/kiln/services/audio.md "Entity ids"). Since 0.2.0-dev.33.31, on a body moving at 20 m/s or more, the 10 m grow
    /// by half a second of its travel, and a sound that doesn't loop also goes to the clients it reaches within four seconds.</summary>
    /// <seealso cref="VolumeOf"/>
    public static SoundHandle PlayOn(SoundId cue, EntityId entity, float volume = 1f)
    {
        if (entity.IsNone) throw new ArgumentException("no entity", nameof(entity));
        if (AudioCore.ServerSide)
        {
            Services.RequireTickThread("Sound.PlayOn (server)");
            var at = World.Transform(entity)?.Position ?? throw new ArgumentException($"entity {entity} has no position", nameof(entity));
            return AudioRelay.Play(AudioRelay.KindOn, cue, SoundScene.Game, at, entity, volume, AudioCore.Radius(cue, 0), 0, EntityId.None);
        }
        return AudioCore.PlayLocal(cue, SoundScene.Game, AudioNative.Follow, entity, default, volume, 0);
    }

    /// <summary>A looping sound that stays on <paramref name="entity"/> for whoever comes near (a creature's wind, a
    /// burning golem). Since 0.2.0-dev.33.28.
    /// <para>Server: every Kiln client within <paramref name="radius"/> metres (0 = the cue's max distance, else 60 m) hears
    /// it, those who are there now and those who come later (checked twice a second); it stops for one who goes past one
    /// and a half times the radius. A client that comes near gets the volume, pitch and place as last set
    /// (<see cref="SetVolume"/>, <see cref="SetPitch"/>, <see cref="SetPosition"/>, which ends following). It ends for
    /// everyone on <see cref="Stop"/>, when the entity is gone, and when the mod unloads. A cue that doesn't loop plays as
    /// <see cref="PlayOn"/> does. A client from before this version that is there hears it too, at the cue's own pitch.</para>
    /// <para>Client: as <see cref="PlayOn"/>: this player's own sound only.</para></summary>
    /// <seealso cref="PlayOn"/>
    public static SoundHandle PlayLoopOn(SoundId cue, EntityId entity, float volume = 1f, float radius = 0)
    {
        if (entity.IsNone) throw new ArgumentException("no entity", nameof(entity));
        if (AudioCore.ServerSide)
        {
            Services.RequireTickThread("Sound.PlayLoopOn (server)");
            var at = AudioRelay.Place(entity) ?? throw new ArgumentException($"entity {entity} has no position", nameof(entity));
            return AudioRelay.PlayLoop(cue, entity, at, volume, AudioCore.Radius(cue, radius));
        }
        return AudioCore.PlayLocal(cue, SoundScene.Game, AudioNative.Follow, entity, default, volume, 0);
    }

    /// <summary>Server: a 2D sound for one player (their Kiln client). Client: plays only when
    /// <paramref name="player"/> is the local player.</summary>
    /// <seealso cref="VolumeOf"/>
    public static SoundHandle PlayFor(EntityId player, SoundId cue, float volume = 1f)
    {
        var s = CookIndex.Cue(cue.Cue)?.DefaultScene ?? SoundScene.Ui;
        if (s == SoundScene.Game) s = SoundScene.Ui;
        if (AudioCore.ServerSide) return AudioRelay.Play(AudioRelay.Kind2D, cue, s, default, EntityId.None, volume, 0, 0, player);
        return player == Client.LocalPlayer ? AudioCore.PlayLocal(cue, s, 0, EntityId.None, default, volume, 0) : SoundHandle.None;
    }

    /// <summary>Music (the Music scene, the player's music slider) in Kiln's music slot: starting one stops the previous
    /// Kiln track (fading over <paramref name="fadeIn"/>, at least 250 ms). With <paramref name="fadeIn"/> the track starts
    /// silent and Kiln fades it up to <paramref name="volume"/>, linearly (<see cref="VolumeOf"/> reads where it is; since
    /// 0.2.0-dev.33.24: before, it started at full volume). Use a cue cooked with <c>loop</c> for a track that repeats. Server: relayed
    /// to every Kiln client.</summary>
    /// <seealso cref="VolumeOf"/>
    public static SoundHandle PlayMusic(SoundId cue, float volume = 1f, TimeSpan fadeIn = default)
    {
        var fade = Math.Max(0, fadeIn.Ticks * 100);
        if (AudioCore.ServerSide) return AudioRelay.Play(AudioRelay.KindMusic, cue, SoundScene.Music, default, EntityId.None, volume, 0, fade, EntityId.None);
        return AudioCore.PlayLocal(cue, SoundScene.Music, AudioNative.MusicSlot, EntityId.None, default, volume, fade);
    }

    /// <summary>Stops a sound (any thread on a client; tick thread for server handles). <paramref name="fade"/> 0 =
    /// at once; the game's own sounds use 20-100 ms.</summary>
    public static void Stop(SoundHandle h, TimeSpan fade = default)
    {
        if (h.IsNone) return;
        if (h.IsRemote)
        {
            AudioRelay.Stop(h, fade);
            return;
        }
        var t = AudioNative.T;
        if (t != null) t->Stop(h.Value, Math.Max(0, fade.Ticks * 100));
    }

    /// <summary>Changes a sound's volume (0..1, clamped; a value that is not a number is ignored), optionally fading:
    /// Kiln moves it from where it stands now (a fade running is cut there) to <paramref name="volume"/>, linearly over
    /// <paramref name="fade"/>, a step each frame (since 0.2.0-dev.33.24: before, the change was instant, as the game ignores its own
    /// fade argument). <see cref="VolumeOf"/> reads it back. A sound that has not started yet starts at it (or fades in to
    /// it). A voice-over line or narration has no volume of its own (the player's setting): nothing changes.
    /// <para>Client: any thread. A server's (relayed) handle: sent to the Kiln clients that play it (a client from before
    /// 0.2.0-dev.33.28 ignores it) and set on a host's own copy; any thread, and a call off the tick thread is sent with the next
    /// tick.</para></summary>
    /// <seealso cref="VolumeOf"/>
    [AnyThread]
    public static void SetVolume(SoundHandle h, float volume, TimeSpan fade = default)
    {
        if (h.IsNone || !float.IsFinite(volume)) return;
        var v = Math.Clamp(volume, 0f, 1f);
        if (h.IsRemote)
        {
            AudioRelay.SetVolume(h, v, fade);
            return;
        }
        var t = AudioNative.T;
        if (t == null) return;
        t->SetVolume(h.Value, v, AudioCore.FadeNs(fade));
    }

    /// <summary>The sound's volume now, 0 to 1, in the terms <see cref="SetVolume"/> and the play calls take (not times
    /// the cue's own volume or the player's slider): the last <see cref="SetVolume"/> or the play's volume, and during a
    /// fade (<see cref="SetVolume"/>'s, <see cref="PlayMusic"/>'s fade-in) the point it has reached. A sound that has not
    /// started yet reads the volume it starts at (0 with a fade-in). Since 0.2.0-dev.33.28.
    /// <para>Client: kiln.audio's value. A server's (relayed) handle: the last volume sent (a fade's target: the clients
    /// step the fade), while the server can know it still plays: until <see cref="Stop"/>, its mod unloading, the next
    /// <see cref="PlayMusic"/> for a music track, the end of a cooked one-shot's length, or, for a <see cref="SoundScene.Game"/>
    /// or <see cref="SoundScene.Ambience"/> sound and a <see cref="PlayOn"/> one, the end of its hosted world (a client's
    /// world end stops those; a mod for both sides stays loaded, and the next hosted world doesn't read them). The server can't
    /// see a loop or any of the game's own cues end (no client reports it), so such a sound reads its last volume until one
    /// of those happens, also after it has ended on the clients. Of those the server keeps 4096: past that it lets the game's own
    /// cues go first, oldest first, and a mod's cue cooked with <c>loop</c> last; one it has let go of reads null.
    /// A <see cref="PlayLoopOn"/> sound is always kept.</para>
    /// <para>Null for <see cref="SoundHandle.None"/>, an unknown or expired handle, a sound that has ended or been stopped
    /// (from the stop on, as <see cref="State"/> reads it), a voice-over line or narration (the player's setting), and
    /// where kiln.audio is not here or older. Never throws, also when a mod that has unloaded calls it.</para></summary>
    /// <seealso cref="SetVolume"/>
    /// <seealso cref="Play2D"/>
    /// <seealso cref="PlayAt"/>
    /// <seealso cref="PlayOn"/>
    /// <seealso cref="PlayFor"/>
    /// <seealso cref="PlayMusic"/>
    [AnyThread]
    public static float? VolumeOf(SoundHandle h)
    {
        if (h.IsNone) return null;
        if (h.IsRemote) return AudioRelay.VolumeOf(h.Value);
        if (!AudioNative.HasVolume) return null;
        float v;
        return AudioNative.T->Volume(h.Value, &v) == AudioNative.Ok ? v : null;
    }

    /// <summary>Changes a playing sound's pitch, which is its speed: 1 is the sound as recorded, 2 is twice as fast and an
    /// octave up, 0.5 half as fast and an octave down. It replaces the pitch the cue started with (a cue with a random
    /// pitch no longer has it). Clamped to 0.01..16; a value that is not a number above 0 is ignored. With
    /// <paramref name="fade"/> Kiln moves from the pitch set before (from 1 when none was) to this one, a step each frame.
    /// A sound that has not started yet starts at it. A cooked one-shot played slower is not cut at its cooked length.
    /// A voice-over line or narration keeps its own. Since 0.2.0-dev.33.28; nothing happens where kiln.audio is older or
    /// this game build has no pitch setter. <see cref="PitchOf"/> reads it back.
    /// <para>Client: any thread. A server's (relayed) handle: sent to the Kiln clients that play it (an older client
    /// ignores it) and set on a host's own copy, as <see cref="SetVolume"/> is.</para></summary>
    /// <seealso cref="PitchOf"/>
    [AnyThread]
    public static void SetPitch(SoundHandle h, float pitch, TimeSpan fade = default)
    {
        if (h.IsNone || !float.IsFinite(pitch) || pitch <= 0) return;
        var v = Math.Clamp(pitch, AudioCore.PitchMin, AudioCore.PitchMax);
        if (h.IsRemote)
        {
            AudioRelay.SetPitch(h, v, fade);
            return;
        }
        if (!AudioNative.HasPitch) return;
        Lengths.Pitched(h, v);  // before the set: the length sweep must never see the slow sound with the old deadline
        AudioNative.T->SetPitch(h.Value, v, AudioCore.FadeNs(fade));
    }

    /// <summary>The pitch set on a playing sound (<see cref="SetPitch"/>), during a fade the point it has reached. Null when
    /// none was set (it plays at its cue's own pitch), for an unknown, ended or stopped sound, a voice-over line or
    /// narration, and where kiln.audio is older. A server's (relayed) handle: the last pitch sent, while the server can
    /// know the sound plays (as <see cref="VolumeOf"/>). Never throws. Since 0.2.0-dev.33.28.</summary>
    /// <seealso cref="SetPitch"/>
    [AnyThread]
    public static float? PitchOf(SoundHandle h)
    {
        if (h.IsNone) return null;
        if (h.IsRemote) return AudioRelay.PitchOf(h.Value);
        if (!AudioNative.HasPitch) return null;
        float v;
        return AudioNative.T->Pitch(h.Value, &v) == AudioNative.Ok && v > 0 ? v : null;
    }

    /// <summary>Moves a playing sound (ends following an entity). <see cref="Info"/> reads the position back on a client.
    /// <para>Client: any thread. A server's (relayed) handle: sent to the Kiln clients that play it (a client from before
    /// 0.2.0-dev.33.28 ignores it) and set on a host's own copy, as <see cref="SetVolume"/> is. The server has no read of a relayed
    /// sound's position: where it plays is the clients' (<see cref="Info"/> there); a <see cref="PlayOn"/> sound follows
    /// its entity, whose position the server reads itself.</para></summary>
    /// <seealso cref="Info"/>
    [AnyThread]
    public static void SetPosition(SoundHandle h, WorldPosition at)
    {
        if (h.IsNone || !double.IsFinite(at.X) || !double.IsFinite(at.Y) || !double.IsFinite(at.Z)) return;
        if (h.IsRemote)
        {
            AudioRelay.SetPosition(h, at);
            return;
        }
        var t = AudioNative.T;
        if (t == null) return;
        var v = new AudioNative.Vec3(at);
        t->SetPosition(h.Value, &v);
    }

    /// <summary>True while the sound is queued or playing (false once a one-shot ended, after <see cref="Stop"/>, for
    /// unknown handles, and for server handles).</summary>
    [AnyThread]
    public static bool IsPlaying(SoundHandle h) => State(h) is SoundState.Pending or SoundState.Playing;

    /// <summary>The handle's state (client).</summary>
    [AnyThread]
    public static SoundState State(SoundHandle h)
    {
        var t = AudioNative.T;
        if (t == null || h.IsNone || h.IsRemote) return SoundState.None;
        var state = (SoundState)t->State(h.Value);
        if (state != SoundState.Stopped || !Lengths.EndedUnheard(h)) return state;
        // as Info tells it: the sound may have ended by itself (its entity gone) just before Kiln's stop
        var i = new AudioNative.Info { Size = (uint)sizeof(AudioNative.Info) };
        return t->GetInfo(h.Value, &i) == AudioNative.Ok ? Lengths.Told(h, state, (SoundEndReason)i.Reason).State : SoundState.Failed;
    }

    /// <summary>Details of a handle (client), null when unknown.</summary>
    [AnyThread]
    public static SoundInfo? Info(SoundHandle h)
    {
        var t = AudioNative.T;
        if (t == null || h.IsNone || h.IsRemote) return null;
        var i = new AudioNative.Info { Size = (uint)sizeof(AudioNative.Info) };
        if (t->GetInfo(h.Value, &i) != AudioNative.Ok) return null;
        if (!SoundSceneNames.TryFrom(i.Scene, out var scene, out var why))
        {
            SoundSceneNames.Warn(why);
            return null;
        }
        var (state, reason) = Lengths.Told(h, (SoundState)i.State, (SoundEndReason)i.Reason);
        return new SoundInfo(h, state, reason, scene, i.Instance,
            (int)i.Thread, new EntityId(i.Entity), (i.Flags & 1) != 0, (i.Flags & 2) != 0,
            i.LanguageSlot < 5 ? CookIndex.Slots[i.LanguageSlot] : null,
            i.StartedMs != 0 ? TimeSpan.FromMilliseconds(i.StartedMs - i.QueuedMs) : null,
            i.StartedMs != 0 ? TimeSpan.FromMilliseconds((i.EndedMs != 0 ? i.EndedMs : (ulong)Environment.TickCount64) - i.StartedMs) : null,
            i.Position.ToPosition());
    }

    /// <summary>Stops every sound the calling mod started (client).</summary>
    public static int StopAll(TimeSpan fade = default)
    {
        var t = AudioNative.T;
        if (t == null) return 0;
        return (int)t->StopOwner(Services.CallerOwner, Math.Max(0, fade.Ticks * 100));
    }

    /// <summary>Makes the vanilla (or any) cue <paramref name="cue"/> play <paramref name="replacement"/>'s takes and
    /// settings: the replacement's SoundContainerResource bytes are served for the cue (Kiln.Assets override, owned by
    /// the calling mod). Applies when the game next loads the cue; for cues the game has loaded already, put the
    /// override in assets.json instead (boot time). False when kiln.assets is off or the replacement is unknown.</summary>
    /// <seealso cref="ReplacementOf"/>
    public static bool Replace(SoundId cue, SoundId replacement)
    {
        if (!Assets.Available || cue.IsNone || replacement.IsNone) return false;
        var bytes = Assets.ReadResource(new AssetKey(replacement.Cue, AudioCore.ContainerType));
        if (bytes is null) return false;
        Assets.Override(new AssetKey(cue.Cue, AudioCore.ContainerType), bytes);
        // INT3 (G12's seam): the asset registry names the replacement: the cue's entry lists this reference in usedBy (the
        // layer itself stays the immediate one above, as before the Gate; a Gate write would wait for a world's turn)
        Assets.DeclareReference(ReplaceReference(cue, replacement, ModContext.CurrentMod?.Info.Id));
        SoundReplacements.Note(cue, replacement);
        AudioLog.Info($"cue {cue} now plays {replacement}'s takes ({bytes.Length} B container)");
        return true;
    }

    /// <summary>The cue the calling mod's <see cref="Replace"/> made <paramref name="cue"/> play, or null: it replaced nothing there,
    /// <see cref="Restore"/> undid it, kiln.assets is off (Replace answered false), or a late call of a mod that has unloaded (its
    /// overrides were reverted with it). The caller's own, as Replace and Restore act on the calling mod's override: another
    /// mod's replacement of the same cue reads in that mod, and one that lies above this mod's is not seen here. A replacement made
    /// another way (an <c>assets.json</c> override, or <see cref="Assets"/> directly) is not one of Replace's, nor is a removal
    /// made that way. Any thread: the mod's tick, its own code on a thread of its own, or a task it started. Null outside mod
    /// code. Since 1.0.</summary>
    /// <seealso cref="Replace"/>
    /// <seealso cref="Restore"/>
    [AnyThread]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose code reads
    public static SoundId? ReplacementOf(SoundId cue) => SoundReplacements.Of(cue, System.Reflection.Assembly.GetCallingAssembly());

    /// <summary>The asset registry reference of a <see cref="Replace"/> (kiln_assets.h ref_declare), or "" without a mod.</summary>
    internal static string ReplaceReference(SoundId cue, SoundId replacement, string? mod)
    {
        if (string.IsNullOrEmpty(mod)) return "";
        var doc = new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = ReplaceReferenceId(cue, mod),
            ["kind"] = "sound",
            ["asset"] = "game:sound/" + cue.Cue.ToString("D"),
            ["mod"] = mod,
            ["label"] = $"{mod}: cue {cue.Cue:D} plays game:sound/{replacement.Cue:D}'s takes (Sound.Replace)",
            ["source"] = "code",
            ["state"] = "replaced by game:sound/" + replacement.Cue.ToString("D"),
        };
        return doc.ToJsonString();
    }

    internal static string ReplaceReferenceId(SoundId cue, string mod) => mod + ":sound/replace." + cue.Cue.ToString("N");

    /// <summary>Undoes <see cref="Replace"/> for <paramref name="cue"/> (the calling mod's override).</summary>
    /// <seealso cref="ReplacementOf"/>
    public static void Restore(SoundId cue)
    {
        if (!Assets.Available || cue.IsNone) return;
        Assets.RemoveResource(new AssetKey(cue.Cue, AudioCore.ContainerType));
        SoundReplacements.Forget(cue);
        if (ModContext.CurrentMod?.Info.Id is { Length: > 0 } mod) Assets.RemoveReference(ReplaceReferenceId(cue, mod));
    }

    /// <summary>What a mod's cook says about a cue (null: not a cooked cue of a loaded mod, e.g. vanilla).</summary>
    [AnyThread]
    public static CueInfo? Describe(SoundId cue)
    {
        if (CookIndex.Cue(cue.Cue) is null) CookIndex.ScanLoadedMods();
        return CookIndex.Cue(cue.Cue);
    }

    /// <summary>kiln.audio's state (client), null on a server or unsupported build.</summary>
    [AnyThread]
    public static AudioStatus? Status
    {
        get
        {
            var t = AudioNative.T;
            if (t == null) return null;
            var s = new AudioNative.Status { Size = (uint)sizeof(AudioNative.Status) };
            if (t->GetStatus(&s) != AudioNative.Ok) return null;
            var scenes = new uint[7];
            for (var i = 0; i < 7; i++) scenes[i] = s.Scenes[i];
            foreach (var scene in SoundSceneNames.Public)
                scenes[(int)scene] = SoundSceneNames.TryTo(scene, out var raw, out _) && raw < scenes.Length
                    ? s.Scenes[(int)raw] : 0;
            return new AudioStatus((s.Flags & AudioNative.HasPlay) != 0, (s.Flags & AudioNative.System) != 0,
                (s.Flags & AudioNative.HasVoiceover) != 0, (s.Flags & AudioNative.HasNarration) != 0,
                (s.Flags & AudioNative.Manager) != 0, (s.Flags & AudioNative.Frames) != 0, (int)s.MainThread,
                s.VoiceLanguage, AudioCore.LanguageKey(s.VoiceLanguage), s.VoiceVolume, s.LoreMode, s.LoreQueued, s.Live,
                s.Played, s.Failed, s.GameStarts, s.GameStartsOffMain, s.GameThreads, scenes);
        }
    }

    /// <summary>Diagnostics as JSON (status, recent handles, the game's own SoundStart threads).</summary>
    [AnyThread]
    public static string StatusJson()
    {
        var t = AudioNative.T;
        if (t == null) return "{\"available\":false}";
        nuint n = 0;
        t->StatusJson(null, 0, &n);
        var buf = new byte[(int)n + 1];
        fixed (byte* p = buf)
            if (t->StatusJson(p, (nuint)buf.Length, &n) != AudioNative.Ok) return "{}";
        return System.Text.Encoding.UTF8.GetString(buf, 0, (int)n);
    }
}

/// <summary>Shared plumbing of Sound / Voiceover / the relay.</summary>
internal static unsafe class AudioCore
{
    public const uint RemoteBit = 0x8000_0000;
    public const float PitchMin = 0.01f, PitchMax = 16f;  // kiln.audio's own clamp (kiln_audio.h set_pitch)
    public static readonly uint ContainerType = Assets.TypeHash("keen::SoundContainerResource");
    private static readonly object Lock = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    static AudioCore() => AudioStartup.Ensure();

    /// <summary>Client playback works (kiln.audio up and the sound system captured).</summary>
    public static bool LocalAvailable
    {
        get
        {
            var t = AudioNative.T;
            if (t == null) return false;
            var s = new AudioNative.Status { Size = (uint)sizeof(AudioNative.Status) };
            return t->GetStatus(&s) == AudioNative.Ok && (s.Flags & AudioNative.System) != 0;
        }
    }

    /// <summary>The call is server code: a dedicated server, or a hosting client's server thread (anything but the
    /// game's main thread). Such calls relay to Kiln clients (and play on the host's own client).</summary>
    /// <summary>Whether a call here is server code. On a hosting client only the server world's tick thread is: the client
    /// thread, the main thread and thread-pool continuations play on the host's own client (a thread-pool call used to count
    /// as server code and threw on the calls that need the tick thread).</summary>
    public static bool ServerSide => Client.IsDedicatedServer || (Client.IsHosting && Game.IsTickThread && !Client.IsClientThread);

    public static CookIndex IndexOf(string modId)
    {
        var m = Mods.All.FirstOrDefault(x => x.Id == modId) ?? throw new ArgumentException($"mod '{modId}' is not loaded", nameof(modId));
        return CookIndex.For(m.Id, m.Directory);
    }

    public static float Radius(SoundId cue, float radius) =>
        radius > 0 ? radius : (float)(CookIndex.Cue(cue.Cue)?.MaxDistance ?? 60);

    /// <summary>A volume fade as ns for kiln.audio, which steps it itself: 0 for none (or a negative one); one too long for
    /// ns (over 290 years) is the longest there is, not wrapped round to none.</summary>
    public static long FadeNs(TimeSpan fade) =>
        fade.Ticks <= 0 ? 0 : fade.Ticks >= long.MaxValue / TimeSpan.NanosecondsPerTick ? long.MaxValue : fade.Ticks * TimeSpan.NanosecondsPerTick;

    public static ulong Owner()
    {
        var mod = ModContext.CurrentMod;
        if (mod is null) return 0;
        lock (Lock)
        {
            // TryOnRetiring, as Kiln.Vfx's VfxCore.Caller: a mod that is already gone (a late call) is not watched, so no
            // cleanup is left stored on it and this set never holds it. Its owner is revoked: kiln.audio plays nothing for it.
            if (!Watched.Contains(mod) && mod.TryOnRetiring(() =>
                {
                    var t = AudioNative.T;
                    if (t != null)
                    {
                        var n = t->StopOwner(mod.Owner, 50_000_000);
                        if (n > 0) AudioLog.Info($"{mod.Info.Id} unloaded: {n} sound(s) stopped");
                    }
                    Subtitles.Retire(mod);
                    AudioRelay.Retire(mod);  // its relayed sounds (server code): stopped on the clients, forgotten here
                    lock (Lock) Watched.Remove(mod);
                }))
                Watched.Add(mod);
        }
        return mod.Owner;
    }

    public static SoundHandle PlayLocal(SoundId cue, SoundScene scene, uint flags, EntityId entity, WorldPosition at,
        float volume, long fadeNs, float verifyRadius = 0)
    {
        var t = AudioNative.T;
        if (t == null || cue.IsNone) return SoundHandle.None;
        if (!SoundSceneNames.TryTo(scene, out var rawScene, out var why))
        {
            SoundSceneNames.Warn(why);
            return SoundHandle.None;
        }
        var p = new AudioNative.Play
        {
            Size = (uint)sizeof(AudioNative.Play),
            Flags = flags,
            Scene = rawScene,
            Entity = entity.Value,
            Position = new AudioNative.Vec3(at),
            Volume = float.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 1f,
            VerifyRadius = verifyRadius,
            FadeInNs = fadeNs,
        };
        AudioNative.WriteGuid(cue.Cue, p.Cue);
        var h = new SoundHandle(t->Play(Owner(), &p));
        if (!h.IsNone && CookIndex.Cue(cue.Cue) is { Loop: false, DurationMs: > 0 } c) Lengths.Track(h, c.DurationMs, null, cue.Cue);
        return h;
    }

    public static string LanguageKey(uint languageId) => languageId switch
    {
        0 => "",
        3 => "de",
        5 => "fr",
        7 => "es",
        20 => "zh",
        _ => "en",
    };
}

/// <summary>
/// One-shots of a mod's cooked audio end at their cooked length. kiln.audio reads a sound as playing while the game's instance
/// exists, and the game keeps the instance of a streamed take (over 1 s) alive after its audio has ended, for seconds or until
/// the world ends (seen in a client: a 2 s streamed tone read Playing 11 s, 15 s and 74 s; a 2.4 s narration held the head of
/// the lore queue 14.7 s, so the game kept ducking music and the next lore line waited). A cooked take's length is known, so a
/// sound, voice-over line or narration still playing past its length plus a margin is stopped (a 30 ms fade: the audio is over),
/// which frees the instance and lets the lore queue move on, and it reads Stopped/Finished. Looping cues and the game's own
/// cues (no cooked length) keep the instance rule.
/// A take the game never read (kiln.assets, streamed takes only) was never heard: such a sound is stopped the same way, and
/// reads Failed/StartFailed with a warning.
/// The length is the longest the take can run: the cue's pitch may stretch it (see <see cref="Lengths.Stretch"/>).
/// </summary>
internal static unsafe class Lengths
{
    // Stretch: by cue (a line has one per voice language), how much longer than cooked its take can run
    private sealed record Tracked(SoundHandle Handle, int DurationMs, VoiceoverInfo? Line, Guid Cue, Dictionary<Guid, double> Stretch)
    {
        public double Slowest { get; init; } = 1;  // the lowest pitch SetPitch asked for, if below 1
    }

    private static readonly object Lock = new();
    private static readonly Dictionary<uint, Tracked> Live = new();
    private static readonly Dictionary<uint, long> Ended = new();  // handle -> when it was ended at its length
    private static readonly Dictionary<uint, long> Unheard = new();  // the same, its takes never read
    private static Timer? _timer;
    private static int _logged, _unreadable;

    /// <summary>A cue's <c>pitch</c> and <c>pitchRandomness</c> in its SoundContainerResource as the game gets it now (so a
    /// package cooked earlier counts too); null when it cannot be read.</summary>
    internal static Func<Guid, (double Pitch, double Randomness)?> PitchOf = static cue =>
        ReflectedResources.Get(cue, "keen::SoundContainerResource") is { } c
            ? (c.Get<double>("pitch"), c.Get<double>("pitchRandomness"))
            : null;

    /// <summary>1 / the cue's lowest pitch, never below 1. The game plays a take at pitch ± pitchRandomness times its speed,
    /// not below 0.01 (docs/re/audio.md 3.4). A cue kiln.assets does not serve here (a dedicated server has none: cues are
    /// client entries of a mod's assets) has the pitch its cook wrote into audio.json.</summary>
    private static double Stretch(Guid cue)
    {
        (double Pitch, double Randomness)? read = null;
        try
        {
            read = PitchOf(cue);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (Interlocked.Exchange(ref _unreadable, 1) == 0)
                AudioLog.Warn($"cue {cue}: its pitch cannot be read, so the one in its audio.json counts, else its cooked length (said once): {e.Message}");
        }
        if ((read ?? CookIndex.Pitch(cue)) is not { } p) return 1;
        var lowest = Math.Max(p.Pitch - Math.Abs(p.Randomness), 0.01);
        return double.IsFinite(lowest) ? Math.Max(1, 1 / lowest) : 1;
    }

    private static int Longest(int durationMs, double stretch) => (int)Math.Min(1e9, Math.Ceiling(durationMs * stretch));

    /// <summary>The longest a cooked take of <paramref name="cue"/> can run (its pitch may stretch it), in milliseconds. Not under
    /// a lock: kiln.assets takes one of its own.</summary>
    public static int LongestMs(Guid cue, int durationMs) => Longest(durationMs, Stretch(cue));

    /// <summary>The margin past the cooked length: a streamed take may start a little after its instance (its first read).</summary>
    public static int MarginMs(int durationMs) => Math.Max(500, durationMs / 4);

    /// <summary>Watches a handle: a sound with its cooked length, or a voice-over line / narration (length per voice language).</summary>
    public static void Track(SoundHandle h, int durationMs, VoiceoverInfo? line, Guid cue = default)
    {
        if (h.IsNone || h.IsRemote || (durationMs <= 0 && line is null)) return;
        var stretch = new Dictionary<Guid, double>();  // read here, outside Lock: kiln.assets takes a lock of its own
        foreach (var c in line is null ? [cue] : line.Languages.Values.Where(l => l is not null).Select(l => l!.Cue))
            stretch[c] = Stretch(c);
        lock (Lock)
        {
            Live[h.Value] = new Tracked(h, durationMs, line, cue, stretch);
            _timer ??= ModAttribution.WithoutModFlow(() => new Timer(_ => Sweep(), null, 100, 100));  // made in a mod's call: not its flow
        }
    }

    /// <summary>SetPitch on a watched sound: a lower pitch makes it run longer. The lowest asked for counts for the whole
    /// sound, so it is never cut early (it may be ended a little later than it could have been).</summary>
    public static void Pitched(SoundHandle h, float pitch)
    {
        lock (Lock)
            if (Live.TryGetValue(h.Value, out var x) && pitch < x.Slowest) Live[h.Value] = x with { Slowest = pitch };
    }

    public static bool EndedByLength(SoundHandle h)
    {
        lock (Lock) return Ended.ContainsKey(h.Value);
    }

    public static bool EndedUnheard(SoundHandle h)
    {
        lock (Lock) return Unheard.ContainsKey(h.Value);
    }

    /// <summary>Tests: another table counts its handles from the start again, so no number keeps its old end, and nothing
    /// looks for kiln.audio in the background until the next sound is watched.</summary>
    internal static void ForgetForTests()
    {
        lock (Lock)
        {
            Live.Clear();
            Ended.Clear();
            Unheard.Clear();
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>A handle's state and reason as Kiln tells them: its own stop at the cooked length reads Finished.</summary>
    public static (SoundState State, SoundEndReason Reason) Told(SoundHandle h, SoundState state, SoundEndReason reason)
    {
        lock (Lock)
        {
            if (state == SoundState.Stopped && reason == SoundEndReason.Stopped)
            {
                if (Ended.ContainsKey(h.Value)) reason = SoundEndReason.Finished;
                else if (Unheard.ContainsKey(h.Value)) (state, reason) = (SoundState.Failed, SoundEndReason.StartFailed);
            }
        }
        return (state, reason);
    }

    /// <summary>The longest the handle's take can run and its cue (a line: in the voice language it plays in).</summary>
    private static (int Length, Guid Cue) TakeOf(Tracked x, uint languageSlot)
    {
        var (length, cue) = (x.DurationMs, x.Cue);
        if (x.Line is not null)
        {
            if (languageSlot >= CookIndex.Slots.Length) return default;
            if (!x.Line.Languages.TryGetValue(CookIndex.Slots[languageSlot], out var l) || l is null) return default;
            (length, cue) = (l.DurationMs, l.Cue);
        }
        return (Longest(length, Math.Max(x.Stretch.GetValueOrDefault(cue, 1), 1 / x.Slowest)), cue);
    }

    private static void Sweep()
    {
        var t = AudioNative.T;
        if (t == null) return;
        var now = Environment.TickCount64;
        List<(Tracked X, int Length, Guid Cue)> due = new();
        List<(uint Id, Tracked X, int Length, Guid Cue)> reading = new();  // started narrations
        void End(uint id, Tracked x, int length, Guid cue)
        {
            Live.Remove(id);
            due.Add((x, length, cue));
        }
        lock (Lock)
        {
            foreach (var (id, x) in Live.ToArray())
            {
                var i = new AudioNative.Info { Size = (uint)sizeof(AudioNative.Info) };
                if (t->GetInfo(id, &i) != AudioNative.Ok || (SoundState)i.State is SoundState.Stopped or SoundState.Failed or SoundState.None)
                {
                    Live.Remove(id);
                    continue;
                }
                if ((SoundState)i.State != SoundState.Playing || i.StartedMs == 0) continue;
                var (length, cue) = TakeOf(x, i.LanguageSlot);
                if (length <= 0)
                {
                    if (x.Line is not null && i.LanguageSlot < CookIndex.Slots.Length) Live.Remove(id);  // no length for this voice language
                    continue;
                }
                if (i.Kind == AudioNative.KindNarration) reading.Add((id, x, length, cue));
                if (now - (long)i.StartedMs >= length + MarginMs(length)) End(id, x, length, cue);
            }
            // The game's lore queue keeps one entry per line: read once, it is over for every handle that joined it. One that
            // joined late would hold the queue for its own length.
            foreach (var over in reading.Where(r => !Live.ContainsKey(r.Id)).ToArray())
                foreach (var (id, x, length, cue) in reading)
                    if (x.Line?.Id == over.X.Line?.Id && Live.ContainsKey(id)) End(id, x, length, cue);
            foreach (var map in new[] { Ended, Unheard })
                foreach (var k in map.Where(kv => now - kv.Value > 120_000).Select(kv => kv.Key).ToList()) map.Remove(k);
            if (Live.Count == 0)
            {
                _timer?.Dispose();
                _timer = null;
            }
        }
        foreach (var (x, length, cue) in due)
        {
            // asked outside Lock: kiln.assets takes a lock of its own
            var unheard = AudioNative.NeverRead(CookIndex.Takes(cue));
            lock (Lock) (unheard ? Unheard : Ended)[x.Handle.Value] = now;  // before the Stop: a read right after it says why
            t->Stop(x.Handle.Value, 30_000_000);
            var pitched = x.Stretch.GetValueOrDefault(cue, 1) > 1 || x.Slowest < 1 ? " at its lowest pitch" : "";
            var text = $"{x.Handle} still playing {MarginMs(length)} ms past its cooked length{pitched} ({length} ms): ended";
            text += unheard ? ", never heard (the game never read its sound)" : " (the game did not end it)";
            if (Interlocked.Increment(ref _logged) > 20) AudioLog.Debug(text);
            else if (unheard) AudioLog.Warn(text);
            else AudioLog.Info(text);
        }
    }
}
