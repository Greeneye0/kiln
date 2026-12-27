// SPDX-License-Identifier: MIT
// Carries CharacterData.Carried with the character, the way the game carries its character save (docs/re/characters.md):
// the client holds the character, offers it when it joins, and the server sends it back at each world save.
//
// The game's own path can't carry this: the character file has a fixed list of block types, and its player_knowledge drops
// ids the server's static map lacks at every load (a character passing through a server without the mod would lose them). So
// channel "kiln:character" v1 (not required), and a sidecar in the client's kiln/data/characters/, never in the save folder:
// the game's migration scan moves unknown files there, and Steam cloud owns the other set. In a hosted game the local player's
// sidecar is read and written directly (written by Kiln.Saves' writer, off the tick: CharacterSidecar).
//
//   server -> client  CharHello    the player is in game: which character, does this server take imports
//   client -> server  CharOffer    the sidecar: revision + mod -> key -> JSON
//   server -> client  CharResult   what happened to the offer
//   server -> client  CharUpdate   changes since what the client has, at a world save (also: the server's copy was newer)
//   client -> server  CharAck      written
//
// The newest revision wins; on a tie the server's copy stays. A vanilla client never answers: its data stays on the server.
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>Server to client, sent when the player is in game: which character this is and whether the server takes carried data.</summary>
/// <param name="Character">The game's character id.</param>
/// <param name="World">The world's id, or null when it is not known.</param>
/// <param name="Imports">The server takes carried data from clients (<c>importProgress</c> in <c>characters.json</c>).</param>
/// <param name="MaxBytes">The largest offer the server takes, in bytes of JSON values.</param>
/// <param name="Revision">The server's revision of this character's carried data.</param>
public sealed record CharHello(Guid Character, string? World, bool Imports, int MaxBytes, long Revision)
{
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string[]? ImportMods { get; init; }
}

/// <summary>Client to server: the character's carried data as the client's sidecar holds it.</summary>
/// <param name="Character">The game's character id.</param>
/// <param name="Revision">The client's revision of the carried data.</param>
/// <param name="Mods">The data, by mod id and then key, as JSON values.</param>
public sealed record CharOffer(Guid Character, long Revision, Dictionary<string, Dictionary<string, JsonElement>> Mods);

/// <summary>Server to client: what happened to an offer.</summary>
/// <param name="Character">The game's character id.</param>
/// <param name="Accepted">The server took the offer.</param>
/// <param name="Reason">Why: <c>taken</c>, or the reason the offer was not taken.</param>
/// <param name="Revision">The server's revision of the carried data after the answer.</param>
/// <param name="Applied">Mod ids loaded on the server whose data came in.</param>
/// <param name="Kept">Mod ids not loaded on the server: their data is stored and passed on, nothing reads it.</param>
/// <param name="Dropped">Entries left out of the offer: a mod id that is not valid, or <c>mod/key</c> of a value that was broken or too big.</param>
public sealed record CharResult(Guid Character, bool Accepted, string Reason, long Revision, List<string> Applied, List<string> Kept, List<string> Dropped);

/// <summary>A null value removes the key.</summary>
/// <param name="Character">The game's character id.</param>
/// <param name="Revision">The revision the client has after applying the changes.</param>
/// <param name="Changes">The changed values by mod id and then key, as JSON; null removes the key.</param>
/// <param name="Final">True for the last update of a session: the character left, or the server is shutting down.</param>
public sealed record CharUpdate(Guid Character, long Revision, Dictionary<string, Dictionary<string, JsonElement?>> Changes, bool Final);

/// <summary>Client to server: an update was written to the client's sidecar.</summary>
/// <param name="Character">The game's character id.</param>
/// <param name="Revision">The revision the client wrote.</param>
public sealed record CharAck(Guid Character, long Revision);

/// <summary>Lab peers (tools/nettest) have no player: they say which character they pretend to be.</summary>
/// <param name="Character">The character the lab peer pretends to be.</param>
/// <param name="Account">The account key it pretends to play under.</param>
/// <param name="Local">True to act as the local player of a hosted game, whose sidecar is read and written directly.</param>
public sealed record CharLabJoin(Guid Character, ulong Account, bool Local = false);

/// <summary>A lab peer (tools/nettest) leaves: its character is no longer in game.</summary>
/// <param name="Character">The character that left.</param>
public sealed record CharLabLeave(Guid Character);

internal static class CharacterSync
{
    internal const string ChannelName = "kiln:character";
    private static NetChannel? _channel;
    private static bool _started;
    private static ulong _ticks;
    private static CharacterSettings _settings = new();
    private sealed record ClientHelloState(NetPeer Server, Guid Character, string? World);
    private static ClientHelloState? _clientHello;
    private static bool _clientSaid;  // client: the first update written in this visit was said
    private static long _imports, _refused, _kept, _dropped, _updates, _updateBytes, _sidecarWrites;
    private static readonly Dictionary<uint, Session> Sessions = new();
    private static readonly Dictionary<uint, Session> LabSessions = new();

    /// <summary>Closed sessions whose character's last storage pair may still commit: the game's leave save (and a closing
    /// hosted world's final save) is written after Kiln saw the player leave. Storage only, never progress.</summary>
    private static readonly List<Session> Leaving = new();
    internal static readonly TimeSpan LeavingTime = TimeSpan.FromSeconds(120);

    /// <summary>What a closed visit's acknowledgements are matched to, also after this server stopped sending to it: the
    /// newest 32. <see cref="Waiting"/> is the session's own list, so what goes out after the close is in it.</summary>
    private sealed record ClosedVisit(int Number, string Who, Guid Character, uint Peer, List<long> Waiting);
    private static readonly List<ClosedVisit> Closed = new();
    private static int _visits;

    /// <summary>How long a restore waits before its cause is said.</summary>
    internal static readonly TimeSpan StorageWaitReport = TimeSpan.FromSeconds(30);

    /// <summary>How often a hello is sent again while the client's offer is awaited. Longer than the 2 s after which
    /// kiln.net drops a queued message, so one waits at a time.</summary>
    internal static readonly TimeSpan HelloRepeat = TimeSpan.FromSeconds(3);

    /// <summary>Asking on after the offer window, when the storage decision is taken without the offer: this often, and at
    /// most <see cref="HelloLateTries"/> times (a client whose file is too large never answers and warns each time).</summary>
    internal static readonly TimeSpan HelloLate = TimeSpan.FromSeconds(30);
    internal const int HelloLateTries = 10;

    /// <summary>The monotonic clock of the time limits here (the offer window, <see cref="HelloRepeat"/>, <see cref="LeavingTime"/>,
    /// <see cref="StorageWaitReport"/>): a count of steps is not one, a server runs more than a hosted game's 25 a second.
    /// Tests set their own, so no test waits.</summary>
    internal static Func<TimeSpan> Clock { get; set; } = InstanceStore.SystemClock;

    /// <summary>Puts a hello on the wire; false when it did not go out. Tests set their own.</summary>
    internal static Func<NetPeer, CharHello, bool> HelloSender { get; set; } = static (peer, hello) => _channel!.SendTo(peer, hello);

    /// <summary>Puts an update on the wire; false when it did not go out. Tests set their own.</summary>
    internal static Func<NetPeer, CharUpdate, bool> UpdateSender { get; set; } = static (peer, update) => _channel?.SendTo(peer, update) ?? false;

    private sealed class Session(CharacterKey key, EntityId entity, string name)
    {
        public readonly CharacterKey Key = key;
        public readonly EntityId Entity = entity;
        public readonly string Name = name;
        public NetPeer? Peer;
        public bool Local, HelloTried, HelloSent, Speaks, Offered;
        /// <summary>This machine's player: their file is held by another program and could not be read yet. Until it could be,
        /// the visit knows nothing of it and writes nothing to it.</summary>
        public bool SidecarDue;
        public uint Handle;
        public ulong Serial;  // the player entity's: another one is another visit
        public bool ServerOwned, ValuesOffered;
        public PartRule? ImportRule;
        public bool ProgressAllowed = true, StorageTrusted = true, StorageJoined;
        /// <summary>Why a <see cref="CharacterImportingEvent"/> handler refused this session's progress import (null: none
        /// did). Decided once per session: a later handler change or a resent offer does not undo it.</summary>
        public string? Veto;
        public readonly StorageOfferWindow StorageWindow = new(Clock());
        public TimeSpan? HelloAgain;  // when a hello that went out is sent again; null: it asks for no answer
        public TimeSpan HelloAt;      // the last try
        public int LateHellos;        // tries after the window
        /// <summary>A late offer with a newer revision: the number the player's copy keeps, and only storage and give numbers
        /// go to it (null: the usual updates).</summary>
        public long? KeptRevision;
        /// <summary>This server's storage does not go to the player's copy this visit: it came too late and holds what this
        /// server has not had (or is not judged yet).</summary>
        public bool StorageKept;
        public bool StorageRestored;  // this visit's Join ran
        public string? LateCopy;      // a late offer's storage that waits for it
        /// <summary>The revision of the last update that went out, and the one the client said it has written (0: none).</summary>
        public long LastSent, Confirmed;
        /// <summary>Which visit this is since Kiln started: kiln.log tells a closed one from the next by it.</summary>
        public readonly int Visit = ++_visits;
        /// <summary>The revisions sent to a remote player that no acknowledgement has named yet (the newest 8).</summary>
        public readonly List<long> Waiting = new();
        public readonly StorageOfferWindow HelloWindow = new(Clock());  // server-owned: its StorageWindow is decided at the join; stops during a freeze
        public string? StorageOffer;
        public TimeSpan? StorageWaitSince;
        public HashSet<string>? StorageWaitSaid;

        /// <summary>What the client has (per its last ack), what went out last.</summary>
        public Dictionary<(string Mod, string Key), string> Acked = new();
        public Dictionary<(string Mod, string Key), string>? Sent;
        public long SentRevision;
        public TimeSpan LeavingUntil;
        public override string ToString() => $"{Name} character {Key}";
    }

    public static CharacterSyncStatus Status =>
        new(_started, _channel is not null, !ServerCharacters.Enabled && _settings.ImportProgress, Sessions.Count + LabSessions.Count, _imports, _refused, _kept, _dropped, _updates, _updateBytes, _sidecarWrites);

    public static void EnsureStarted()
    {
        if (_started) return;
        _started = true;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // the channel and the tick are Kiln's, not the calling mod's
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            if (Network.Available)
                _channel = Network.Channel(ChannelName, "1", required: false, maxMessageBytes: 256 * 1024)
                    .RegisterJson<CharHello>(OnHello, NetDirection.ToClient)
                    .RegisterJson<CharOffer>(OnOffer, NetDirection.ToServer)
                    .RegisterJson<CharResult>(OnResult, NetDirection.ToClient)
                    .RegisterJson<CharUpdate>(OnUpdate, NetDirection.ToClient)
                    .RegisterJson<CharAck>(OnAck, NetDirection.ToServer)
                    .RegisterJson<CharLabJoin>(OnLabJoin, NetDirection.ToServer)
                    .RegisterJson<CharLabLeave>(OnLabLeave, NetDirection.ToServer);
            ServiceTick.Add("characters", Tick);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: channel {ChannelName}: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    /// <summary>A character in game here: a player's session, a lab peer's, or a hosted game's own player.</summary>
    internal readonly record struct LiveCharacter(CharacterKey Key, EntityId Entity, NetPeer? Peer, bool Lab, bool Local);

    /// <summary>The characters with a session now (Kiln.ModValues: the live associations its writes and streams need).
    /// Tick thread. A player's peer is looked up now (null for a hosted game's own player and before kiln.net knows it).</summary>
    internal static IReadOnlyList<LiveCharacter> Live()
    {
        var list = new List<LiveCharacter>(Sessions.Count + LabSessions.Count);
        foreach (var s in Sessions.Values)
            list.Add(new LiveCharacter(s.Key, s.Entity, s.Local ? null : s.Peer ?? (Network.Available ? Network.PeerOf(s.Entity) : null), false, s.Local));
        foreach (var s in LabSessions.Values) list.Add(new LiveCharacter(s.Key, EntityId.None, s.Local ? null : s.Peer, true, s.Local));
        return list;
    }

    // Independent of the ordinary offer. Reissuing a ModValues hello after definitions change
    // must never re-open an import for the same character visit.
    internal static PartRule? ValueImport(CharacterKey key, bool consume)
    {
        var session = Sessions.Values.FirstOrDefault(s => s.Key == key && s.ServerOwned && s.ProgressAllowed && !s.ValuesOffered);
        if (session is null) return null;
        if (consume) session.ValuesOffered = true;
        return session.ImportRule;
    }

    /// <summary>The players' sessions now: the visits of Kiln.Saves' carried values (CarriedSync) are these, with the
    /// hosted-local and server-owned state this file decided. Tick thread.</summary>
    internal static IEnumerable<(EntityId Entity, CharacterKey Key, string Name, bool Local, bool ServerOwned)> Visits() =>
        Sessions.Values.Select(s => (s.Entity, s.Key, s.Name, s.Local, s.ServerOwned));

    internal enum Progress
    {
        /// <summary>The visit's progress import let its carried values be decided (taken, refused for itself, or none came).</summary>
        Open,

        /// <summary>The player's progress offer is still due, or came late and asked no mod: one may yet refuse the visit's import.</summary>
        Waiting,

        /// <summary>A <see cref="CharacterImportingEvent"/> handler refused the visit's progress import.</summary>
        Vetoed,
    }

    /// <summary>What the ordinary progress import of <paramref name="player"/>'s session as <paramref name="character"/>
    /// says for its carried values (CarriedSync, and a claim of a kept carried offer): a refusal by a mod's
    /// <see cref="CharacterImportingEvent"/> handler holds for the whole session (<paramref name="reason"/>). Open with no
    /// such session (none of this file's), for a hosted game's own player once its sidecar was read (at the session's start, or
    /// when the program that holds the file lets go), a server-owned one, one whose imports are off here (its carried values
    /// are refused by the same setting), one whose offer came, and a player whose game has no kiln:character. A late offer newer than this server's copy takes
    /// nothing in (<see cref="Decide"/>), so no handler was asked: with one there, it is no answer. Tick thread.</summary>
    internal static Progress ProgressGate(EntityId player, CharacterKey character, out string reason)
    {
        reason = "";
        if (player.IsNone || !Sessions.TryGetValue(player.Value, out var s) || s.Key != character) return Progress.Open;
        if (s.Veto is { } veto)
        {
            reason = veto;
            return Progress.Vetoed;
        }
        if (s.ServerOwned || !s.ProgressAllowed) return Progress.Open;
        if (s.KeptRevision is not null && Events.HasSubscribers<CharacterImportingEvent>()) return Progress.Waiting;
        if (s.Local) return s.SidecarDue ? Progress.Waiting : Progress.Open;
        if (s.Offered) return Progress.Open;
        var peer = s.Peer ?? (Network.Available ? Network.PeerOf(s.Entity) : null);
        return peer is { State: NetPeerState.Ready } && !peer.HasChannel(ChannelName) ? Progress.Open : Progress.Waiting;
    }

    /// <summary>The progress offer came late and is not taken, and a mod that may refuse the visit's import was not asked: no
    /// answer comes in this visit any more.</summary>
    internal static bool ProgressUnasked(EntityId player, CharacterKey character) =>
        ProgressGate(player, character, out _) == Progress.Waiting && Sessions[player.Value].KeptRevision is not null;

    /// <summary>The player's own copy of their character may still be on its way (ItemCosts.Give waits for it).</summary>
    internal static bool Awaited(EntityId player)
    {
        if (!_started || ServerCharacters.Status is { Requested: true, Enabled: false }) return false;
        if (!Sessions.TryGetValue(player.Value, out var s)) return true;  // not looked at yet: within a second of joining
        if (s.Local) return s.SidecarDue && !s.StorageWindow.Missed;
        if (s.ServerOwned || s.Offered || _channel is null || !(s.ProgressAllowed || s.StorageTrusted)) return false;
        return !s.StorageWindow.Missed && !(Network.PeerOf(s.Entity) is { State: NetPeerState.Ready } peer && !peer.HasChannel(ChannelName));
    }

    private static ClientHelloState? ActiveClientHello()
    {
        var h = Volatile.Read(ref _clientHello);
        if (h is null) return null;
        if (h.Server.State == NetPeerState.Closed)
        {
            Interlocked.CompareExchange(ref _clientHello, null, h);
            return null;
        }
        if (Network.Available && !ReferenceEquals(Network.Server, h.Server))
        {
            Interlocked.CompareExchange(ref _clientHello, null, h);
            return null;
        }
        return h;
    }

    /// <summary>Client side: the character the server said this player joined with (empty before its hello or after leaving that server).</summary>
    internal static Guid ClientCharacter => ActiveClientHello()?.Character ?? Guid.Empty;

    /// <summary>Client side: the world id the server sent in its hello (null when unknown, before hello, or after leaving that server).</summary>
    internal static string? ClientWorld => ActiveClientHello()?.World;

    /// <summary>Client side (main thread only): reads the local player's character display name from the client world's
    /// <c>CustomPlayerStringsSystem</c> via <c>kiln.items.client</c>, or null when unavailable or absent.</summary>
    internal static string? ReadClientCharacterName(EntityId entity)
    {
        if (entity.IsNone || !Client.Available || !Client.IsClientThread || !ClientItems.ReadsAvailable) return null;
        try
        {
            var name = ClientItems.ContainerName(entity);
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static void ResetClientHelloForTests() => Volatile.Write(ref _clientHello, null);

    // ---------------------------------------------------------------------------------------------- server side ----
    private static void Tick(in TickInfo tick)
    {
        if (++_ticks % 25 != 0 || !Lifecycle.IsServerRunning || !Players.Available) return;
        if (ServerCharacters.Status is { Requested: true, Enabled: false }) return;
        var present = new HashSet<uint>();
        foreach (var p in Players.All)
        {
            if (!p.InGame || p.Entity.IsNone) continue;
            present.Add(p.Entity.Value);
            var key = CharacterStore.KeyOf(p);
            if (Sessions.TryGetValue(p.Entity.Value, out var s))
            {
                if (s.Key == key && s.Handle == p.Handle && s.Serial == ((PlayerRef)p).Entity.Serial) continue;
                Close(s);
                Sessions.Remove(p.Entity.Value);
            }
            if (key.IsNone) continue;
            // A session imports progress and decides storage. Before the world's data is read (a hosted world before its
            // load or first save, or a deferred load) that would land in records the load then replaces.
            if (!SavesRuntime.WorldDataReady) continue;
            CharacterStore.RememberLast(key, CharacterStore.LegacyIds(p));
            if (key.IsAccountOnly) continue;  // no character id on this build: nothing can travel
            _settings = CharacterSettings.Load();
            Returned(key);
            SavesRuntime.Store.Storage.NewVisit(key);
            s = Sessions[p.Entity.Value] = new Session(key, p.Entity, p.Name)
            { Handle = p.Handle, Serial = ((PlayerRef)p).Entity.Serial, ProgressAllowed = _settings.ImportProgress,
                StorageTrusted = _settings.Storage?.TrustClient ?? false };
            if (ServerCharacters.Enabled)
            {
                s.ServerOwned = true;
                s.ImportRule = ServerCharacters.TakeImportRule(p.Handle, key);
                s.ProgressAllowed &= s.ImportRule != null;
                s.StorageTrusted = false;
                s.StorageWindow.Poll(Clock(), true);  // server storage only, no client decision to wait for
            }
            s.Local = !s.ServerOwned && Client.Available && Client.IsHosting && (p.Slot == 0 || Client.LocalPlayer == p.Entity);
            SavesRuntime.Log(LogLevel.Info, $"characters: {s} (visit {s.Visit}) in game{(s.Local ? " (this machine's player)" : "")}; imports {(s.ProgressAllowed ? "allowed" : "refused here")}");
            if (s.Local) OfferSidecar(s);
        }
        foreach (var gone in Sessions.Keys.Where(e => !present.Contains(e)).ToArray())
        {
            Close(Sessions[gone]);
            Sessions.Remove(gone);
        }
        DropExpiredLeaving();
        foreach (var s in Sessions.Values)
        {
            if (!s.Local)
            {
                var peer = Network.PeerOf(s.Entity);
                var vanilla = peer is { State: NetPeerState.Ready } && !peer.HasChannel(ChannelName);
                if (s.StorageWindow.Poll(Clock(), vanilla) && s.StorageWindow.TimedOut)
                    SavesRuntime.Log(LogLevel.Warn, $"player-storage: {s}: client offer late (15 second timeout); using server candidates, a later offer is not loaded this session");
                if (s.ServerOwned) s.HelloWindow.Poll(Clock(), false);  // only its time counts: no hello goes to a vanilla peer
                if (_channel is not null && peer is { State: NetPeerState.Ready } && !vanilla) Greet(s, peer);
            }
            else if (s.SidecarDue) OfferHeldSidecar(s);
            RestoreStorage(s);
        }
    }

    internal static void DropExpiredLeaving() => Retire(l => Clock() > l.LeavingUntil);

    /// <summary>The character is back: its new session carries storage from now on.</summary>
    internal static void Returned(CharacterKey key) => Retire(l => l.Key == key);

    /// <summary>Stops sending to closed visits. Which of their updates no acknowledgement has named is said; one that
    /// comes later is still matched to its visit (<see cref="Closed"/>).</summary>
    private static void Retire(Predicate<Session> which)
    {
        foreach (var s in Leaving)
            if (which(s) && s.Waiting.Count > 0)
                SavesRuntime.Log(LogLevel.Info, $"characters: {s} (visit {s.Visit}): no acknowledgement from its game for revision {string.Join(", ", s.Waiting)} so far; whether it wrote that is not known here");
        Leaving.RemoveAll(which);
    }

    /// <summary>A hosted game: this machine's player. Client and server are one process, so the sidecar is read directly.</summary>
    private static void OfferSidecar(Session s)
    {
        if (CharacterSidecar.TryLoad(s.Key.Id) is not { } file)
        {
            // Not an empty offer: this world would take the character for one that has nothing (or only its older copy here),
            // and its next save would put that over the file.
            if (!s.SidecarDue)
                SavesRuntime.Log(LogLevel.Warn, $"characters: {s}: another program holds its sidecar; it is read as soon as it can be, and nothing is written to it before");
            s.SidecarDue = true;
            return;
        }
        s.SidecarDue = false;
        var r = Decide(s, file.Revision, file.Mods);
        SavesRuntime.Log(LogLevel.Info, $"characters: {s}: its sidecar (revision {file.Revision}): {r.Reason}");
    }

    /// <summary>The file could not be read when the visit began: tried again at every check. As for a joined player whose offer
    /// does not come, the extra storage waits fifteen seconds for it; after that the world's own copy is used, and what is read
    /// later counts as a late offer (<see cref="Decide"/>).</summary>
    private static void OfferHeldSidecar(Session s)
    {
        OfferSidecar(s);
        if (s.SidecarDue && s.StorageWindow.Poll(Clock(), false))
            SavesRuntime.Log(LogLevel.Warn, $"player-storage: {s}: its sidecar could not be read for 15 seconds; using this world's copy, one read later is not loaded this session");
    }

    /// <summary>Says hello to a ready Kiln peer: without it the client offers nothing. While the offer window is open (a
    /// character this server owns: for the fifteen seconds of its <see cref="Session.HelloWindow"/>, its profile's kept mod
    /// data is asked for at this one join only), a hello that did not go out is tried again at the next check, and one that
    /// asks for the offer is sent again every <see cref="HelloRepeat"/> until the offer is here: kiln.net can report a message sent and
    /// still drop it. After the window a hello that asks for the offer goes on every <see cref="HelloLate"/>, at most
    /// <see cref="HelloLateTries"/> times: the offer comes too late to restore from, but it turns the updates on
    /// (<see cref="Decide"/>). Not for a character this server owns: it has no updates to send back.</summary>
    private static void Greet(Session s, NetPeer peer)
    {
        var over = (s.ServerOwned ? s.HelloWindow : s.StorageWindow).Decided;
        if (s.HelloTried)
        {
            if (s.Offered) return;
            if (!over)
            {
                if (s.HelloSent && (s.HelloAgain is not { } again || Clock() < again)) return;
            }
            else if (s.ServerOwned || s.HelloAgain is null || s.LateHellos >= HelloLateTries || Clock() < s.HelloAt + HelloLate) return;
        }
        if (over) s.LateHellos++;
        s.Peer = peer;
        SendHello(s);
    }

    private static void SendHello(Session s)
    {
        s.HelloTried = true;
        s.HelloAt = Clock();
        // Even an untrusted copy may withhold stale server storage, but can never add records here.
        var imports = s.ProgressAllowed || (!s.ServerOwned && SavesRuntime.Store.Storage.Native is not null);
        s.HelloSent = HelloSender(s.Peer!, new CharHello(s.Key.Id, SavesRuntime.WorldId, imports, _settings.MaxImportBytes, CharacterStore.RevisionOf(s.Key))
        {
            ImportMods = s.ServerOwned && imports ? ServerModData.OfferMods(s.ImportRule) : null,
        });
        s.HelloAgain = imports ? Clock() + HelloRepeat : null;
    }

    private static void Close(Session s)
    {
        try
        {
            if (s.Speaks && !s.ServerOwned) SavesRuntime.Store.Storage.PublishLanded(s.Key);
            Push(s, final: true);
        }
        catch (Exception e)
        {
            SavesRuntime.Log(LogLevel.Warn, $"characters: closing {s}: {e.Message}");
        }
        // (a session that sent something is kept for its acknowledgements, too)
        if (s.Speaks && (s.LastSent > 0 || (s.StorageTrusted && SavesRuntime.Store.Storage.Native is not null)))
        {
            Returned(s.Key);  // an earlier visit of the same character that is still kept
            s.LeavingUntil = Clock() + LeavingTime;
            Leaving.Add(s);
            if (!s.Local && s.Peer is { } peer)
            {
                Closed.Add(new ClosedVisit(s.Visit, s.ToString(), s.Key.Id, peer.Id, s.Waiting));
                if (Closed.Count > 32) Closed.RemoveAt(0);
            }
        }
        // one line a visit: how far the player's copy got
        var sent = s.LastSent > 0 ? $"; the last revision sent to its copy: {s.LastSent}{(s.Confirmed == s.LastSent ? "" : " (not confirmed yet)")}"
            : !s.ServerOwned && (s.HelloTried || s.Local) ? $"; its copy was never updated in this visit{(s.Offered || s.Local ? "" : " (its game offered nothing)")}"
            : "";
        if (s.StorageKept) sent += "; its own extra storage was left as it came";
        SavesRuntime.Log(LogLevel.Info, $"characters: {s} (visit {s.Visit}) left{sent}");
    }

    /// <summary>An update went out: what the end of the visit, a late acknowledgement and the next join go by.</summary>
    private static void Went(Session s, long revision, Dictionary<string, Dictionary<string, JsonElement?>> changes)
    {
        s.LastSent = revision;
        var left = 0L;
        if (changes.GetValueOrDefault(PlayerStorageStore.Mod)?.GetValueOrDefault(PlayerStorageStore.Key) is { } storage)
        {
            if (!s.Local && s.KeptRevision is null) left = revision;  // the next join looks for it in their copy (Decide)
            CharacterStore.SetStorageSent(s.Key, PlayerStorageDocument.PairId(storage));
            if (s.Local) SavesRuntime.Store.Storage.Arrived(s.Key, storage.GetRawText());
        }
        if (s.Local) s.Confirmed = revision;  // written here, no acknowledgement comes
        else if (!s.Waiting.Contains(revision))
        {
            s.Waiting.Add(revision);
            if (s.Waiting.Count > 8) s.Waiting.RemoveAt(0);
        }
        CharacterStore.SetSent(s.Key, revision);
        CharacterStore.SetLeft(s.Key, left);
    }

    /// <summary>A closed session's storage pair that committed after it closed (its leave save): sent once, alone. Nothing
    /// else of the character is sent or deleted, since the session no longer follows the character's progress.</summary>
    private static void PushLeavingStorage(Session s)
    {
        if (s.ServerOwned || s.StorageKept || !s.StorageTrusted || s.Key.Id == Guid.Empty || SavesRuntime.Store.Storage.Carried(s.Key) is not { } storage) return;
        var at = (Mod: PlayerStorageStore.Mod, Key: PlayerStorageStore.Key);
        if ((s.Sent is not null && s.Sent.TryGetValue(at, out var sent) && sent == storage) || (s.Acked.TryGetValue(at, out var acked) && acked == storage)) return;
        var revision = s.KeptRevision ?? CharacterStore.RevisionOf(s.Key) + 1;
        var changes = new Dictionary<string, Dictionary<string, JsonElement?>>(StringComparer.Ordinal)
        { [at.Mod] = new(StringComparer.Ordinal) { [at.Key] = Parse(storage) } };
        (s.Sent ??= new())[at] = storage;
        _updates++;
        _updateBytes += storage.Length;
        if (s.Local)
        {
            if (s.KeptRevision is null) CharacterStore.SetRevision(s.Key, revision);
            try
            {
                CharacterSidecar.ApplyLater(s.Key.Id, revision, changes, SavesRuntime.WorldId);  // off the tick (saves-io)
            }
            catch
            {
                s.Sent.Remove(at);  // the file could not be read, so nothing was written: the next save tries again
                throw;
            }
            _sidecarWrites++;
            s.Acked[at] = storage;
            Went(s, revision, changes);
            SavesRuntime.Log(LogLevel.Info, $"characters: {s} (visit {s.Visit}): its leave save's storage written to the sidecar (revision {revision})");
            return;
        }
        if (s.Peer is null) return;
        var delivered = UpdateSender(s.Peer, new CharUpdate(s.Key.Id, revision, changes, true));
        // Only an update that went out moves this server's counter. One the player never got must not make this server's
        // copy look as new as theirs: their next server's first update would tie it, and on the way back this server's
        // older progress would win over what they made there (Decide keeps the server's copy on a tie).
        if (delivered && s.KeptRevision is null) CharacterStore.SetRevision(s.Key, revision);
        if (delivered) Went(s, revision, changes);
        SavesRuntime.Log(delivered ? LogLevel.Info : LogLevel.Warn,
            $"characters: {s} (visit {s.Visit}): its leave save's storage (revision {revision}) {(delivered ? "sent after the session closed" : "could not be sent: the player is gone; the server keeps its copy")}");
    }

    /// <summary>The character left and has not joined again.</summary>
    internal static bool HasLeft(CharacterKey key)
    {
        DropExpiredLeaving();
        return Leaving.Any(l => l.Key == key) && !(Players.Available && Players.All.Any(p => p.InGame && CharacterStore.KeyOf(p) == key));
    }

    /// <summary>A leaver's storage pair reached the disk after its world write (PlayerStorageStore): it goes now.</summary>
    internal static void SendLeft(CharacterKey key)
    {
        foreach (var s in Leaving.Where(l => l.Key == key).ToArray())
        {
            try
            {
                PushLeavingStorage(s);
            }
            catch (Exception e)
            {
                SavesRuntime.Log(LogLevel.Warn, $"characters: sending {s}'s late storage: {e.Message}");
            }
        }
    }

    /// <summary>A world save: where the game sends each character back. Tick thread.</summary>
    internal static void OnWorldSaving(SaveReason reason)
    {
        if (!_started) return;
        foreach (var s in Sessions.Values.Concat(LabSessions.Values))
        {
            try
            {
                Push(s, final: reason == SaveReason.Shutdown);
            }
            catch (Exception e)
            {
                SavesRuntime.Log(LogLevel.Warn, $"characters: sending {s} back: {e.Message}");
            }
        }
        foreach (var s in Leaving.ToArray())
        {
            try
            {
                PushLeavingStorage(s);
            }
            catch (Exception e)
            {
                SavesRuntime.Log(LogLevel.Warn, $"characters: sending {s}'s leave save storage: {e.Message}");
            }
        }
        // Local sessions acknowledge the in-memory merge, not its disk write. An unchanged snapshot must still retry
        // pending bytes after a failed write (also on the final save, when no later change can rescue them).
        CharacterSidecar.RetryPending();
    }

    /// <summary>A hosted world closed: its save has run. The next world starts over.</summary>
    internal static void OnWorldClosing()
    {
        ServerCharacters.OnWorldClosing();
        if (!_started) return;
        foreach (var s in Sessions.Values.Concat(LabSessions.Values)) Close(s);
        Sessions.Clear();
        LabSessions.Clear();
        CharacterSidecar.RetryPending();
        // The store forgets the cache after draining the world's last events, which may still merge a final update.
    }

    private static Dictionary<(string Mod, string Key), string> Flat(IReadOnlyDictionary<string, Dictionary<string, string>> mods)
    {
        var d = new Dictionary<(string, string), string>();
        foreach (var (m, keys) in mods)
            foreach (var (k, v) in keys)
                d[(m, k)] = v;
        return d;
    }

    /// <summary>One text per value, whoever wrote it, so a comparison sees real changes only.</summary>
    private static Dictionary<(string Mod, string Key), string> Canon(Dictionary<(string Mod, string Key), string> d)
    {
        foreach (var at in d.Keys.ToArray())
        {
            try
            {
                d[at] = JsonNode.Parse(d[at])?.ToJsonString() ?? "null";
            }
            catch (JsonException)
            {
                d.Remove(at);
            }
        }
        return d;
    }

    private static CharResult Answer(Session s, bool accepted, string reason, List<string>? applied = null, List<string>? kept = null, List<string>? dropped = null) =>
        new(s.Key.Id, accepted, reason, CharacterStore.RevisionOf(s.Key), applied ?? [], kept ?? [], dropped ?? []);

    private static void RestoreStorage(Session s)
    {
        if (s.StorageJoined || !s.StorageWindow.Decided || SavesRuntime.Store.Storage.Native is not { } native) return;
        if (native.WitnessOf(s.Entity) is not { } witness) return;
        try { SavesRuntime.Store.Storage.Join(s.Key, s.Entity, witness, s.StorageOffer, s.StorageTrusted, s.Local, s.Name); }
        catch (StorageRestoreDeferredException e)
        {
            // A short wait is normal: a new character joins from a world save, while the writer is busy with that save.
            // After 30 s each cause is said once (kiln.items' line names the storages that are not ready).
            var now = Clock();
            s.StorageWaitSince ??= now;
            if (now - s.StorageWaitSince >= StorageWaitReport && (s.StorageWaitSaid ??= []).Count < 6 && s.StorageWaitSaid.Add(e.Message))
                SavesRuntime.Log(LogLevel.Warn, $"player-storage: {s}: the stored copy is still not restored: {e.Message}");
            return; // the next service step tries again
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or FormatException or OverflowException
            or JsonException or ArgumentException or KeyNotFoundException)
        {
            // Storage stays unrestored for this session (captures keep the stored copy); the progress offer and the
            // session's updates must go on regardless.
            s.StorageJoined = true;
            SavesRuntime.Log(LogLevel.Error, $"player-storage: {s}: restore failed, storage stays as stored: {e.Message}");
            return;
        }
        s.StorageJoined = s.StorageRestored = true;
        s.StorageKept = SavesRuntime.Store.Storage.Apart(s.Key);
        if (s.LateCopy is { } copy)
        {
            s.LateCopy = null;
            KeepLate(s, copy);
        }
        Notify(s);
    }

    private static void Notify(Session s)
    {
        if (SavesRuntime.Store.Storage.Notice(s.Key) is { } notice)
        {
            TellStorageNotice(s.Entity, notice); // Plain server chat also reaches vanilla peers without kiln:character.
            if (s.Local) ShowStorageNotice(notice);
            else if (s.Peer is not null && _channel is not null) _channel.SendTo(s.Peer, Answer(s, false, "player-storage: " + notice));
        }
    }

    /// <summary>Too late to restore from. This server's updates would replace that copy on the player's side, so keep its
    /// pairs, and send nothing over storage this server has not had.</summary>
    private static void KeepLate(Session s, string copy)
    {
        try { s.StorageKept = !SavesRuntime.Store.Storage.KeepLate(s.Key, copy); }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or FormatException or OverflowException or JsonException)
        {
            s.StorageKept = true;
            SavesRuntime.Log(LogLevel.Warn, $"player-storage: {s}: late client copy not kept, the player keeps it: {e.Message}");
        }
    }

    /// <summary>Handles what a client (or this machine's sidecar) offers.</summary>
    private static CharResult Decide(Session s, long revision, Dictionary<string, Dictionary<string, string>> offered)
    {
        if (s.ServerOwned)
        {
            if (!s.ProgressAllowed || s.ImportRule is not { } rule)
                return Answer(s, false, "server characters keep their own mod data");
            offered = offered.Where(kv => ServerModData.Keeps(rule, kv.Key)).ToDictionary();
        }
        var late = !s.ServerOwned && s.StorageWindow.Missed;
        var storage = offered.GetValueOrDefault(PlayerStorageStore.Mod)?.GetValueOrDefault(PlayerStorageStore.Key);
        // once a join: whether the copy that came is the one this world last sent
        if (!s.ServerOwned && CharacterStore.SentOf(s.Key) is var last && last > 0)
        {
            // Gone out is not arrived: the player's game may have been closing (kiln#456). An update that is not in their copy
            // stops counting here. Else one update in another world would tie it, and this server's older progress would win
            // over what they made there. (A copy from before the update before it is an old one, and stays older.)
            var (unshown, same) = (false, false);
            if (CharacterStore.LeftOf(s.Key) == last && CharacterStore.RevisionOf(s.Key) == last && revision >= last - 1
                && !SavesRuntime.Store.Storage.Shows(s.Key, storage, out same))
            {
                unshown = true;
                CharacterStore.SetRevision(s.Key, last - 1);
            }
            // (a copy that does not show it and holds the same storage lacks nothing: no line)
            if ((last != revision || unshown) && !same)
                SavesRuntime.Log(LogLevel.Info, $"characters: {s}: offers revision {revision}, this server last sent revision {last} " +
                    (revision < last ? "(its copy is older: it did not get that one, or was restored)"
                    : unshown ? "(its copy does not show that one: it changed elsewhere without it)"
                    : "(its copy is newer: changed elsewhere since)"));
        }
        if (s.StorageTrusted && storage is null) CharacterStore.SetKept(s.Key, 0);  // the player has no copy of their own left
        // ItemCosts.Give's numbers say what is in the bag that came, so the character's own copy of them counts, older or
        // newer than ours (ItemGives.cs, 0.2.0-dev.33.28). A late one is added to ours: gives were made in between.
        if (s.ServerOwned) offered.Remove(ItemGives.Mod);
        else if (s.ProgressAllowed || s.StorageTrusted)
        {
            if (late) ItemGives.OfferedLate(s.Key, offered);
            else ItemGives.Offered(s.Key, offered);
        }
        if (s.StorageWindow.Offer())
        {
            s.StorageOffer = storage;
            RestoreStorage(s);
        }
        else if (late && s.StorageTrusted && storage is not null)
        {
            if (s.StorageRestored)
            {
                KeepLate(s, storage);
                if (s.StorageKept) Notify(s);
            }
            else (s.LateCopy, s.StorageKept) = (storage, true);  // judged when the storage is restored (RestoreStorage)
        }
        // A late offer newer than our copy takes nothing in: what was earned in this visit stays, the player's copy keeps its
        // number (so the next join decides about progress as after a visit with no offer), and only storage and give
        // numbers go to it.
        if (late && revision > CharacterStore.RevisionOf(s.Key))
        {
            s.Speaks = s.ProgressAllowed || s.StorageTrusted;
            s.KeptRevision = revision;
            s.Acked = Canon(Flat(offered));
            return Answer(s, false, $"it came late: this server sends {(s.StorageKept ? "" : "extra storage and ")}give numbers only (revision {CharacterStore.RevisionOf(s.Key)} vs {revision})");
        }
        if (!s.ProgressAllowed)
        {
            _refused++;
            s.Speaks = s.StorageTrusted;
            s.Acked = Canon(Flat(offered));
            return Answer(s, false, "this server keeps its own progress (characters.json importProgress false); storage uses its independent trust setting");
        }
        var serverRevision = CharacterStore.RevisionOf(s.Key);
        if (!s.ServerOwned && revision <= serverRevision)
        {
            // Our copy stays: the client missed something (a crash, a lost sidecar), or there is nothing new. It gets what it lacks.
            s.Speaks = true;
            s.Acked = Canon(Flat(offered));
            // A late one waits for the next world save: a give made in between is in the player's bag only with that save.
            if (!late) Push(s, final: false);
            return Answer(s, false, $"the server's copy is as new or newer (revision {serverRevision} vs {revision})");
        }
        var clean = Validate(s, offered, out var dropped, out var refusal);
        if (refusal is not null)
        {
            _refused++;
            s.Speaks = false;
            SavesRuntime.Log(LogLevel.Warn, $"characters: {s}: offer refused: {refusal}");
            return Answer(s, false, refusal);
        }
        if (Events.HasSubscribers<CharacterImportingEvent>())
        {
            var view = clean.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.Keys.ToList(), StringComparer.Ordinal);
            var ev = Events.Post(new CharacterImportingEvent(s.Key, s.Entity, revision, serverRevision, view));
            if (ev.Canceled)
            {
                _refused++;
                s.Speaks = false;
                s.Veto = ev.Reason;
                SavesRuntime.Log(LogLevel.Info, $"characters: {s}: offer refused: {ev.Reason}");
                return Answer(s, false, ev.Reason);
            }
        }
        var loaded = Mods.All.Where(m => m.IsLoaded).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var applied = clean.Keys.Where(m => loaded.Contains(m) || m.StartsWith("kiln-", StringComparison.Ordinal)).ToList();
        var kept = clean.Keys.Except(applied).ToList();
        // Storage has its own witness/revision decision, never the progress import rule.
        if (clean.TryGetValue(PlayerStorageStore.Mod, out var itemData))
        {
            itemData.Remove(PlayerStorageStore.Key);
            if (itemData.Count == 0) clean.Remove(PlayerStorageStore.Mod);
        }
        if (s.ServerOwned)
        {
            // Preserve explicit set values and any data already initialized by other mods this session.
            CharacterStore.Merge(s.Key, clean);
        }
        else
        {
            CharacterStore.Replace(s.Key, clean);
            CharacterStore.SetRevision(s.Key, revision);
        }
        s.Speaks = !s.ServerOwned;
        s.Acked = Canon(Flat(clean));
        s.Sent = null;
        _imports++;
        _kept += kept.Count;
        _dropped += dropped.Count;
        SavesRuntime.Log(LogLevel.Info, $"characters: {s}: took its carried data, revision {serverRevision} -> {revision}: applied [{string.Join(", ", applied)}], " +
                                        $"kept unread [{string.Join(", ", kept)}], dropped [{string.Join(", ", dropped)}]");
        if (Events.HasSubscribers<CharacterImportedEvent>()) Events.Post(new CharacterImportedEvent(s.Key, s.Entity, revision, applied, kept));
        return Answer(s, true, "taken", applied, kept, dropped);
    }

    /// <summary>The offer's checks. A broken value is dropped from what the server takes (the client keeps its file); caps refuse the
    /// whole offer. Values are parsed here only to prove they are JSON; a mod reads them as its own type later.</summary>
    private static Dictionary<string, Dictionary<string, string>> Validate(Session s, Dictionary<string, Dictionary<string, string>> offered, out List<string> dropped, out string? refusal)
    {
        dropped = [];
        refusal = null;
        var clean = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        long total = 0;
        var keys = 0;
        foreach (var (mod, map) in offered)
        {
            if (!ValidModId(mod))
            {
                dropped.Add(mod);
                continue;
            }
            foreach (var (k, json) in map)
            {
                // ModValues separately validates and imports the explicitly permitted ledger entries.
                if (s.ServerOwned && Array.IndexOf(CharacterStore.ReservedKeys, k) >= 0) continue;
                keys++;
                total += json.Length;
                var limit = mod == PlayerStorageStore.Mod && k == PlayerStorageStore.Key
                    ? Math.Max(_settings.MaxValueBytes, PlayerStorageDocument.MaxBytes)
                    : _settings.MaxValueBytes;
                if (k.Length is 0 or > 200 || json.Length > limit || !IsJson(json))
                {
                    dropped.Add($"{mod}/{k}");
                    continue;
                }
                if (!clean.TryGetValue(mod, out var c)) clean[mod] = c = new Dictionary<string, string>(StringComparer.Ordinal);
                c[k] = json;
            }
        }
        if (total > _settings.MaxImportBytes) refusal = $"{total} bytes (limit {_settings.MaxImportBytes})";
        else if (keys > _settings.MaxKeys) refusal = $"{keys} keys (limit {_settings.MaxKeys})";
        else if (CharacterStore.CharactersOfAccount(s.Key.Account) >= _settings.MaxCharactersPerAccount && !CharacterStore.Snapshot(s.Key).Any())
            refusal = $"this account already has {_settings.MaxCharactersPerAccount} characters here";
        return clean;
    }

    internal static bool ValidModId(string id) =>
        id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':');

    private static bool IsJson(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Sends the client what it lacks, as a new revision. Nothing is sent when nothing changed.</summary>
    private static void Push(Session s, bool final)
    {
        if (s.ServerOwned || !s.Speaks || s.Key.Id == Guid.Empty) return;
        var progress = s.ProgressAllowed && s.KeptRevision is null;
        var mine = progress ? Flat(CharacterStore.Snapshot(s.Key)) : new Dictionary<(string Mod, string Key), string>();
        // a server that keeps its own progress still sends ItemCosts.Give's numbers: they belong to the bag (ItemGives.cs)
        if (!progress && CharacterStore.CarriedJson(s.Key, ItemGives.Mod, ItemGives.Key) is { } given) mine[(ItemGives.Mod, ItemGives.Key)] = given;
        var snap = Canon(mine);
        var storageAt = (Mod: PlayerStorageStore.Mod, Key: PlayerStorageStore.Key);
        snap.Remove(storageAt);
        var storage = s.StorageTrusted && !s.StorageKept ? SavesRuntime.Store.Storage.Carried(s.Key) : null;
        if (storage is not null) snap[storageAt] = storage;
        bool MayDelete((string Mod, string Key) at) => at == storageAt ? storage is not null : progress;
        var changes = new Dictionary<string, Dictionary<string, JsonElement?>>(StringComparer.Ordinal);
        long bytes = 0;
        void Add((string Mod, string Key) at, JsonElement? v)
        {
            if (!changes.TryGetValue(at.Mod, out var m)) changes[at.Mod] = m = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
            m[at.Key] = v;
        }
        foreach (var (at, json) in snap)
        {
            if (s.Acked.TryGetValue(at, out var old) && old == json) continue;
            bytes += json.Length;
            Add(at, Parse(json));
        }
        foreach (var at in s.Acked.Keys)
            if (!snap.ContainsKey(at) && MayDelete(at)) Add(at, null);
        if (changes.Count == 0) return;
        if (bytes > _settings.MaxImportBytes)
        {
            SavesRuntime.Log(LogLevel.Error, $"characters: {s}: {bytes} bytes of changes exceed the limit {_settings.MaxImportBytes}; they stay on this server");
            return;
        }
        var revision = s.KeptRevision ?? s.SentRevision;
        if (s.KeptRevision is null && (s.Sent is null || !Same(s.Sent, snap)))
        {
            revision = CharacterStore.RevisionOf(s.Key) + 1;
            CharacterStore.SetRevision(s.Key, revision);
        }
        s.Sent = snap;
        s.SentRevision = revision;
        _updates++;
        _updateBytes += bytes;
        if (s.Local)
        {
            CharacterSidecar.ApplyLater(s.Key.Id, revision, changes, SavesRuntime.WorldId);  // off the tick (saves-io)
            _sidecarWrites++;
            s.Acked = snap;
            Went(s, revision, changes);
            SavesRuntime.Log(LogLevel.Debug, $"characters: {s}: sidecar at revision {revision}");
            return;
        }
        if (s.Peer is null) return;
        var sent = UpdateSender(s.Peer, new CharUpdate(s.Key.Id, revision, changes, final));
        if (sent) Went(s, revision, changes);
        SavesRuntime.Log(LogLevel.Debug, $"characters: {s}: update revision {revision}, {changes.Sum(c => c.Value.Count)} key(s), {bytes} bytes{(final ? ", final" : "")}{(sent ? "" : " (not sent)")}");
    }

    private static bool Same(Dictionary<(string, string), string> a, Dictionary<(string, string), string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static Session? SessionOf(NetContext ctx)
    {
        if (ctx.Sender.IsLab && ctx.Player.IsNone) return LabSessions.GetValueOrDefault(ctx.Sender.Id);
        return ctx.Player.IsNone ? null : Sessions.GetValueOrDefault(ctx.Player.Value);
    }

    private static void OnOffer(CharOffer m, NetContext ctx)
    {
        if (SessionOf(ctx) is not { } s) return;
        if (m.Character != s.Key.Id)
        {
            _refused++;
            SavesRuntime.Log(LogLevel.Warn, $"characters: {s}: an offer for another character ({m.Character}) was refused");
            ctx.Reply(Answer(s, false, "that is not the character you joined with"));
            return;
        }
        if (s.Offered) return;  // one per session: the character came in once, it doesn't change under a running game
        s.Offered = true;
        s.Peer ??= ctx.Sender;
        var offered = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var (mod, keys) in m.Mods ?? [])
        {
            var d = offered[mod] = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in keys ?? []) d[k] = v.GetRawText();
        }
        ctx.Reply(Decide(s, m.Revision, offered));
    }

    private static void OnAck(CharAck m, NetContext ctx)
    {
        if (SessionOf(ctx) is { } s && m.Character == s.Key.Id)
        {
            if (m.Revision == s.LastSent) s.Confirmed = m.Revision;
            // (a kept number: every update has it, so an ack says nothing about which one; what differs from the offer goes again)
            if (s.KeptRevision is null && s.Sent is not null && m.Revision == s.SentRevision)
            {
                s.Acked = s.Sent;
                SavesRuntime.Store.Storage.Arrived(s.Key, s.Sent.GetValueOrDefault((PlayerStorageStore.Mod, PlayerStorageStore.Key)));
            }
            if (s.Waiting.Remove(m.Revision) || m.Revision == s.LastSent) return;
        }
        // Not this session's: a closed visit's, matched by character, connection and revision, each exactly. Said once, and
        // nothing else follows from it: a late acknowledgement changes no storage.
        if (Closed.FindLast(v => v.Character == m.Character && v.Peer == ctx.Sender.Id && v.Waiting.Contains(m.Revision)) is not { } gone) return;
        gone.Waiting.Remove(m.Revision);
        SavesRuntime.Log(LogLevel.Info, $"characters: {gone.Who} (visit {gone.Number}): the player's game confirmed revision {m.Revision} after the session closed");
    }

    private static void OnLabJoin(CharLabJoin m, NetContext ctx)
    {
        if (ServerCharacters.Status.Requested || !ctx.Sender.IsLab || _channel is null) return;
        var key = new CharacterKey(m.Account, m.Character);
        if (LabSessions.TryGetValue(ctx.Sender.Id, out var old)) Close(old);
        _settings = CharacterSettings.Load();
        var s = LabSessions[ctx.Sender.Id] = new Session(key, EntityId.None, "lab:" + ctx.Sender.Name)
        { Peer = ctx.Sender, Local = m.Local, ProgressAllowed = _settings.ImportProgress, StorageTrusted = _settings.Storage?.TrustClient ?? false };
        SavesRuntime.Log(LogLevel.Info, $"characters: {s} in game (lab peer{(m.Local ? ", as a hosted game's local player" : "")}); imports {(s.ProgressAllowed ? "allowed" : "refused here")}");
        if (m.Local) OfferSidecar(s);
        else SendHello(s);
    }

    private static void OnLabLeave(CharLabLeave m, NetContext ctx)
    {
        if (!ctx.Sender.IsLab || !LabSessions.Remove(ctx.Sender.Id, out var s)) return;
        Close(s);
    }

    // ---------------------------------------------------------------------------------------------- client side ----
    private static void OnHello(CharHello m, NetContext ctx)
    {
        Volatile.Write(ref _clientHello, new ClientHelloState(ctx.Sender, m.Character, string.IsNullOrWhiteSpace(m.World) ? null : m.World.Trim()));
        _clientSaid = false;
        if (!m.Imports)
        {
            SavesRuntime.Log(LogLevel.Info, $"characters: this server keeps its own copy of character {m.Character}'s progress; your sidecar stays as it is");
            return;
        }
        if (OfferOf(m) is { } offer) ctx.Reply(offer);
    }

    /// <summary>What this machine keeps of the character, for the server that asked. Null: no answer.</summary>
    internal static CharOffer? OfferOf(CharHello m)
    {
        if (CharacterSidecar.TryLoad(m.Character) is not { } file)
        {
            // Not an empty offer: the server would take the character for one that has nothing, and its updates would put that
            // over the file. Without an answer it asks again (Greet), and sends no updates before.
            SavesRuntime.Log(LogLevel.Warn, $"characters: character {m.Character}: another program holds its sidecar, so nothing is offered yet; it stays as it is");
            return null;
        }
        var mods = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal);
        var allowed = m.ImportMods?.ToHashSet(StringComparer.Ordinal);
        long size = 0;
        foreach (var (mod, keys) in file.Mods)
        {
            if (allowed != null && !allowed.Contains(mod)) continue;
            mods[mod] = keys.ToDictionary(kv => kv.Key, kv => Parse(kv.Value), StringComparer.Ordinal);
            size += keys.Values.Sum(v => (long)v.Length);
        }
        if (size > m.MaxBytes)
        {
            // No answer: the server treats this client like a vanilla one and leaves the sidecar alone.
            SavesRuntime.Log(LogLevel.Warn, $"characters: character {m.Character}: the sidecar has {size} bytes, this server takes {m.MaxBytes}: not offered");
            return null;
        }
        SavesRuntime.Log(LogLevel.Info, $"characters: joined as character {m.Character}: offering revision {file.Revision}, {mods.Count} mod(s) (the server has revision {m.Revision})");
        return new CharOffer(m.Character, file.Revision, mods);
    }

    private static void OnResult(CharResult m, NetContext ctx)
    {
        if (m.Reason.StartsWith("player-storage: ", StringComparison.Ordinal))
        {
            ShowStorageNotice(m.Reason["player-storage: ".Length..]);
            return;
        }
        SavesRuntime.Log(m.Accepted ? LogLevel.Info : LogLevel.Debug, $"characters: the server {(m.Accepted ? "took" : "did not take")} the offer: {m.Reason} (revision {m.Revision}" +
            $"{(m.Kept.Count > 0 ? $", kept unread: {string.Join(", ", m.Kept)}" : "")}{(m.Dropped.Count > 0 ? $", dropped: {string.Join(", ", m.Dropped)}" : "")})");
    }

    private static void TellStorageNotice(EntityId player, string text)
    {
        SavesRuntime.Log(LogLevel.Warn, $"player-storage: player {player.Value}: {text}");
        try
        {
            var chat = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Kiln.Chat")?.GetType("Kiln.Chat");
            var tell = chat?.GetMethod("Tell", [typeof(EntityId), typeof(string)]);
            if (tell?.Invoke(null, [player, text]) is not true)
                SavesRuntime.Log(LogLevel.Warn, $"player-storage: chat notice for player {player.Value} unavailable; notice retained in kiln.log");
        }
        catch (Exception e) when (e is System.Reflection.TargetInvocationException or ArgumentException or TypeLoadException)
        {
            SavesRuntime.Log(LogLevel.Warn, "player-storage: chat notice unavailable: " + e.Message);
        }
    }

    private static void ShowStorageNotice(string text)
    {
        SavesRuntime.Log(LogLevel.Warn, "player-storage: " + text);
        // As with /instances' optional chat binding, persistence must not pull the UI into a server process.
        try
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Kiln.Ui");
            var ui = assembly?.GetType("Kiln.Ui");
            var kind = assembly?.GetType("Kiln.ToastKind");
            if (ui is null || kind is null) return;
            ui.GetMethod("Toast", [typeof(string), kind, typeof(double)])?.Invoke(null, [text, Enum.Parse(kind, "Warning"), 10d]);
        }
        catch (Exception e) when (e is System.Reflection.TargetInvocationException or ArgumentException or TypeLoadException)
        {
            SavesRuntime.Log(LogLevel.Warn, "player-storage: in-game notice unavailable: " + e.Message);
        }
    }

    private static void OnUpdate(CharUpdate m, NetContext ctx)
    {
        if (ActiveClientHello() is not { } h || !ReferenceEquals(ctx.Sender, h.Server) || m.Character != h.Character || m.Changes is null) return;
        try
        {
            CharacterSidecar.Apply(m.Character, m.Revision, m.Changes, null);
        }
        catch (Exception e)
        {
            // no acknowledgement: the server's log then says it had none
            SavesRuntime.Log(LogLevel.Error, $"characters: character {m.Character}: revision {m.Revision} from the server could not be written ({e.GetType().Name}: {e.Message}); not acknowledged");
            return;
        }
        _sidecarWrites++;
        // the first and the last update of a visit are said, so a log tells how far this copy got; the saves between go at Debug
        SavesRuntime.Log(!_clientSaid || m.Final ? LogLevel.Info : LogLevel.Debug,
            $"characters: character {m.Character}: revision {m.Revision} from the server is on disk{(m.Final ? " (the server's last)" : "")}");
        _clientSaid = true;
        ctx.Reply(new CharAck(m.Character, m.Revision));
    }
}

/// <summary>The client's copy of what a character carries: <c>kiln/data/characters/&lt;id&gt;.json</c> (with one older copy,
/// <c>.prev</c>). Not in the game's save folder: the game's migration scan moves unknown files there, and Steam cloud owns the
/// other set of saves. A copy of a character made with the game's copy function has another id, so it starts without this.</summary>
/// <remarks>
/// <para><b>Off the tick (saves-io, the patch after 0.2.0-dev.32.11).</b> A hosted world's own player had its sidecar read
/// twice, copied to <c>.prev</c> and written with a forced write on the tick thread at every save, twice per save (the
/// request and the world-written event): on a slow disk that was most of a 205 ms tick. Kiln now keeps what it last read or
/// wrote of each file in memory (<see cref="Known"/>), so a merge reads nothing, and the hosted player's file is written by
/// Kiln.Saves' writer (<see cref="ApplyLater"/>, <see cref="SaveWriter.Background"/>): the tick thread only merges and
/// serializes. The writer always writes the newest contents, so a later save's changes are never overwritten by an
/// earlier one still queued, and a write waiting behind another of the same file is done by the first (one write).
/// The client's copy from a server (<see cref="Apply"/>) is still written before its ack. Sidecars are written through
/// (<see cref="WorldStore.Durability.Through"/>), not forced: a crash keeps the old file or the new one, as before.</para>
/// <para>What is in memory is Kiln's own: nothing else writes this folder while the game runs (the launcher refuses to
/// edit or restore it then). A world that closes forgets what it read, including an entry whose pending write finishes
/// after the close. Failed writes are retried at every save/close even without new changes, with bounded retries per job.
/// The shutdown event drains after queuing the final carried update, not only its world confirmation.</para>
/// </remarks>
internal static class CharacterSidecar
{
    internal sealed record Contents(long Revision, Dictionary<string, Dictionary<string, string>> Mods);

    /// <summary>What a file holds, or will hold once its queued write is done.</summary>
    private sealed class Latest
    {
        public required Contents Now;
        public byte[]? Pending;  // the newest contents, not written yet (the writer's job takes them)
        public bool ForgetAfterWrite;  // a world closed while these bytes were pending
    }

    /// <summary>By path, under its own lock (never held across a file operation).</summary>
    private static readonly Dictionary<string, Latest> Known = new(StringComparer.Ordinal);

    /// <summary>One write of the folder at a time: the writer's and a synchronous one.</summary>
    private static readonly object Writing = new();

    private static string Dir => Path.Combine(KilnPaths.Root, "data", "characters");

    internal static string PathOf(Guid id) => Path.Combine(Dir, $"{id:N}.json");

    private static Contents Copy(Contents c) =>
        new(c.Revision, c.Mods.ToDictionary(kv => kv.Key, kv => new Dictionary<string, string>(kv.Value, StringComparer.Ordinal), StringComparer.Ordinal));

    /// <summary>The character's carried data: what Kiln last wrote or read of the file (no file read), else the file, else
    /// its <c>.prev</c>.</summary>
    public static Contents Load(Guid id) => Load(id, out _);

    /// <summary>As <see cref="Load"/>, but null while the file is there and can't be read (another program holds it). Who offers
    /// it to a world, or writes back what it read, must not take such a file for an empty one.</summary>
    internal static Contents? TryLoad(Guid id)
    {
        var read = Load(id, out var unreadable);
        return unreadable ? null : read;
    }

    /// <param name="unreadable">The file is there but could not be read (another program holds it): the contents are empty,
    /// not what it holds, and are not kept as such (read again next time).</param>
    private static Contents Load(Guid id, out bool unreadable)
    {
        var path = PathOf(id);
        unreadable = false;
        lock (Known)
            if (Known.TryGetValue(path, out var known))
                return Copy(known.Now);
        var read = Read(path, out unreadable);
        if (unreadable) return read;
        lock (Known)
            if (!Known.ContainsKey(path))
                Known[path] = new Latest { Now = Copy(read) };
        return read;
    }

    private static readonly TimeSpan HeldWait = TimeSpan.FromMilliseconds(500);
    private static readonly HashSet<string> Held = new(StringComparer.Ordinal);  // waited for in vain: not waited for again until it was read
    private static readonly HashSet<string> Said = new(StringComparer.Ordinal);  // under Held: the log has a line about it since it was last read

    /// <summary>The file's bytes. A program that only looks (a virus scan, a sync) holds a file for a moment, and a character
    /// whose data can't be read starts this visit without it: so half a second is waited, once.</summary>
    private static byte[] ReadPatiently(string path)
    {
        for (var since = Stopwatch.StartNew(); ; Thread.Sleep(20))
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var bytes = new byte[file.Length];
                file.ReadExactly(bytes);
                lock (Held)
                {
                    Held.Remove(path);
                    Said.Remove(path);
                }
                return bytes;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                lock (Held)
                    if (Held.Contains(path) || since.Elapsed >= HeldWait || !File.Exists(path))
                    {
                        Held.Add(path);
                        throw;
                    }
            }
    }

    private static Contents Read(string path, out bool unreadable)
    {
        unreadable = false;
        foreach (var p in new[] { path, path + ".prev" })
        {
            try
            {
                if (!File.Exists(p)) continue;
                WorldStore.Io("read");
                if (JsonNode.Parse(ReadPatiently(p)) is not JsonObject doc) continue;
                var mods = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
                if (doc["mods"] is JsonObject ms)
                    foreach (var (mod, keys) in ms)
                    {
                        if (keys is not JsonObject km) continue;
                        var d = mods[mod] = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var (k, v) in km)
                            if (v is not null) d[k] = v.ToJsonString();
                    }
                return new Contents(doc["revision"]?.GetValue<long>() ?? 0, mods);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // held by another program for a moment (a virus scan, a sync): not empty, and not its older .prev either,
                // which lacks the newest changes; a merge onto either would be written over the file. The same for a held
                // .prev of a file that is gone or damaged: it is all that is left of the character's data
                bool first;
                lock (Held) first = Said.Add(p);
                SavesRuntime.Log(first ? LogLevel.Warn : LogLevel.Debug, $"characters: {Path.GetFileName(p)} could not be read: {e.Message}");
                unreadable = true;
                break;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
            {
                SavesRuntime.Log(LogLevel.Warn, $"characters: {Path.GetFileName(p)} is unusable: {e.Message}");
            }
        }
        return new Contents(0, new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal));
    }

    /// <summary>A world closed: what was read of the files is read again by the next one (what is still to be written
    /// stays, and is written).</summary>
    internal static void Forget()
    {
        lock (Known)
            foreach (var (path, known) in Known.ToArray())
                if (known.Pending is null) Known.Remove(path);
                else known.ForgetAfterWrite = true;  // keep unpersisted data, but not a closed world's clean cache

    }

    private static bool Readable(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            WorldStore.Io("read");
            if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject doc) return false;
            if (doc["revision"] is { } revision && revision.GetValue<long>() < 0) return false;
            if (doc["mods"] is not null && doc["mods"] is not JsonObject) return false;
            return doc["mods"] is not JsonObject mods || mods.All(m => m.Value is JsonObject);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or FormatException or OverflowException)
        {
            return false;
        }
    }

    private static bool FutureStorage(string json)
    {
        try { return JsonNode.Parse(json)?["v"]?.GetValue<int>() > 1; }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return false; }
    }

    /// <summary>Merges changes (keys of mods this update doesn't name stay) and writes the file atomically, now (a client's
    /// copy from its server: acked once written).</summary>
    public static void Apply(Guid id, long revision, Dictionary<string, Dictionary<string, JsonElement?>> changes, string? world)
    {
        var path = Merge(id, revision, changes, world);
        Flush(path);
    }

    /// <summary>As <see cref="Apply"/>, but the file is written by Kiln.Saves' writer, off the tick thread (a hosted world's
    /// own player, at each save); <see cref="Load"/> returns the new contents at once.</summary>
    public static void ApplyLater(Guid id, long revision, Dictionary<string, Dictionary<string, JsonElement?>> changes, string? world)
    {
        Queue(Merge(id, revision, changes, world), world);
    }

    /// <summary>A failed background write must be retried even when no character data changed since its in-memory ack.
    /// Called at every save and close; duplicate queued jobs are harmless (Flush takes only the newest pending bytes).</summary>
    internal static void RetryPending()
    {
        string[] paths;
        lock (Known) paths = Known.Where(kv => kv.Value.Pending is not null).Select(kv => kv.Key).ToArray();
        foreach (var path in paths) Queue(path, null);
    }

    private static void Queue(string path, string? world) =>
        SaveWriter.Shared.Background(new SaveWriter.FileJob
        {
            Epoch = 0, Root = "", WorldId = world, What = $"character sidecar {Path.GetFileName(path)}", Work = () => Flush(path),
        });

    /// <summary>The merge, in memory: the contents become the newest (<see cref="Load"/> sees them); their bytes wait for
    /// <see cref="Flush"/>. Returns the file's path.</summary>
    private static string Merge(Guid id, long revision, Dictionary<string, Dictionary<string, JsonElement?>> changes, string? world)
    {
        var path = PathOf(id);
        var now = Load(id, out var unreadable);
        if (unreadable)
            throw new IOException($"{Path.GetFileName(path)} could not be read, so it is not written over; the change is written once it can be");
        var storageReadOnly = now.Mods.TryGetValue(PlayerStorageStore.Mod, out var itemKeys) && itemKeys.TryGetValue(PlayerStorageStore.Key, out var storageJson)
            && FutureStorage(storageJson);
        foreach (var (mod, keys) in changes)
        {
            if (!CharacterSync.ValidModId(mod)) continue;
            if (!now.Mods.TryGetValue(mod, out var d)) now.Mods[mod] = d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in keys)
            {
                if (storageReadOnly && mod == PlayerStorageStore.Mod && k == PlayerStorageStore.Key) continue;
                if (v is { ValueKind: not JsonValueKind.Null } e) d[k] = e.GetRawText();
                else d.Remove(k);
            }
            if (d.Count == 0) now.Mods.Remove(mod);
        }
        now = now with { Revision = revision };
        var doc = new JsonObject
        {
            ["format"] = 1,
            ["character"] = id.ToString(),
            ["revision"] = revision,
            ["updatedUnixMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        if (world is not null) doc["world"] = world;
        var mods = new JsonObject();
        foreach (var (mod, keys) in now.Mods)
        {
            var o = new JsonObject();
            foreach (var (k, v) in keys) o[k] = JsonNode.Parse(v);
            mods[mod] = o;
        }
        doc["mods"] = mods;
        var bytes = System.Text.Encoding.UTF8.GetBytes(doc.ToJsonString());
        lock (Known) Known[path] = new Latest { Now = now, Pending = bytes };
        return path;
    }

    /// <summary>Replaces a player-side file of Kiln's own (this sidecar, the carried items' copy, CarriedCompanion) atomically
    /// and through to the disk: a <paramref name="readable"/> file becomes <c>.prev</c> first (never a broken file over the
    /// good older copy); an unreadable one is archived (<c>.corrupt-...</c>) first, and when that fails nothing is replaced
    /// (the only copy of the damaged bytes must not disappear). The caller holds its folder's write lock.</summary>
    internal static void Replace(string path, byte[] bytes, bool readable, ref DiskTime disk)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (readable) File.Copy(path, path + ".prev", overwrite: true);
        else if (File.Exists(path))
        {
            var archive = path + ".corrupt-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N");
            WorldStore.WriteAtomic(archive, File.ReadAllBytes(path), ref disk, WorldStore.Durability.Through);
        }
        WorldStore.WriteAtomic(path, bytes, ref disk, WorldStore.Durability.Through);
    }

    /// <summary>Writes the newest contents of <paramref name="path"/> if they are not written yet (a later save's job finds
    /// them written by an earlier one, which took the newest). On a failure they stay to be written by the next write of
    /// the file.</summary>
    private static DiskTime Flush(string path)
    {
        var disk = new DiskTime();
        lock (Writing)
        {
            byte[]? bytes;
            Latest? known;
            lock (Known)
            {
                if (!Known.TryGetValue(path, out known) || known.Pending is null) return disk;
                bytes = known.Pending;
            }
            Replace(path, bytes, Readable(path), ref disk);
            lock (Known)
                if (Known.TryGetValue(path, out var latest) && ReferenceEquals(latest, known) && ReferenceEquals(known.Pending, bytes))
                {
                    known.Pending = null;  // else a newer merge came meanwhile: its own job writes it
                    if (known.ForgetAfterWrite) Known.Remove(path);
                }
        }
        return disk;
    }
}
