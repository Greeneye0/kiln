// SPDX-License-Identifier: MIT
// Item data between worlds (Persist.Carried): the delivery of a character's carried values between a world and the player's
// Kiln, over channel kiln:carried-items v1 (not required), and the admission of what the player's Kiln offers at a join. The
// world's record and its staging are CarriedStore.cs, the player's copy CarriedCompanion.cs, the rules CarriedItems.cs.
//
//   server -> client  CarriedHello   a visit began: the character, the visit's token, the format and size this world takes; again
//                                    until the offer came (kiln.net drops a message that waited 2 s behind a busy join and
//                                    has already said it was sent)
//   client -> server  CarriedOffer   the player's copy as it is (or none, or why it is kept back)
//   server -> client  CarriedResult  what this world did with it
//   server -> client  CarriedUpdate  the character's newest published snapshot (both writes of its save done)
//   client -> server  CarriedAck     the update is on the player's disk (written through)
//
// A visit is one character in game on one player entity, with a token of its own: an offer, an update or an ack of another
// visit is not this one's. A player whose game has no Kiln, or a Kiln without this channel (an older one), gets nothing and
// gives nothing; nor does a visit whose offer did not come within 15 seconds, one this world refused (importProgress off, a
// mod's veto, a damaged record here) or one whose copy is in conflict with this world's (kept here, see CarriedStore.Park).
// Only a visit that answered and whose copy this world's lineage replaces gets updates: the player's copy is never
// overwritten otherwise. The values in an offer come from the player's machine: they are validated whole (codec, ledger,
// pairs, the live items now) and never prove anything. A hosted world's own player reads and writes its copy directly.
// docs/kiln/services/saves.md "Carried values".
namespace Kiln;

internal sealed record CarriedHello(Guid Character, Guid Visit, int Format, int MaxBytes, bool Imports)
{
    public void Encode(NetWriter w) => w.Guid(Character).Guid(Visit).Int32(Format).Int32(MaxBytes).Bool(Imports);

    public static CarriedHello Decode(ref NetReader r) => new(r.Guid(), r.Guid(), r.Int32(), r.Int32(), r.Bool());
}

/// <summary>The player's copy: <see cref="Snapshot"/> (null: none), or <see cref="Withheld"/> with why it was kept back.
/// <see cref="MaxBytes"/>: the largest message the player's game takes on the channel (its kiln.net limit; 0: unknown).</summary>
internal sealed record CarriedOffer(Guid Character, Guid Visit, int Format, int MaxBytes, byte[]? Snapshot, string? Withheld)
{
    public void Encode(NetWriter w) => Write(w, measure: false);

    internal int EncodedSize => Write(new NetWriter(), measure: true);

    private int Write(NetWriter w, bool measure)
    {
        w.Guid(Character).Guid(Visit).Int32(Format).Int32(MaxBytes).Bool(Snapshot is not null);
        if (Snapshot is not null)
        {
            if (measure) w.VarUInt((ulong)Snapshot.Length);
            else w.Bytes(Snapshot);
        }
        w.Bool(Withheld is not null);
        if (Withheld is not null) w.String(Withheld);
        return w.Length + (measure ? Snapshot?.Length ?? 0 : 0);
    }

    public static CarriedOffer Decode(ref NetReader r)
    {
        var character = r.Guid();
        var visit = r.Guid();
        var format = r.Int32();
        var max = r.Int32();
        var snapshot = r.Bool() ? r.Bytes() : null;  // kiln.net already holds the message to the channel's limit
        var withheld = r.Bool() ? r.String(CarriedSync.MaxText) : null;
        return new(character, visit, format, max, snapshot, withheld);
    }
}

internal sealed record CarriedResult(Guid Character, Guid Visit, CarriedVerdict Verdict, string Reason, ulong Revision)
{
    public void Encode(NetWriter w) => w.Guid(Character).Guid(Visit).Byte((byte)Verdict).String(Reason).UInt64(Revision);

    // The log and kept record retain the full reason. The wire has both a text and a message budget.
    internal static string WireReason(string reason, int limit)
    {
        const int envelope = 16 + 16 + 1 + 2 + 8;  // two guids, verdict, VarUInt(MaxText), revision
        var budget = limit > 0 ? Math.Min(CarriedSync.MaxText, limit - envelope) : CarriedSync.MaxText;
        if (budget <= 0) return "";
        if (System.Text.Encoding.UTF8.GetByteCount(reason) <= budget) return reason;
        Span<byte> bytes = stackalloc byte[budget];
        System.Text.Unicode.Utf8.FromUtf16(reason, bytes, out var chars, out _);
        return reason[..chars];
    }

    public static CarriedResult Decode(ref NetReader r) => new(r.Guid(), r.Guid(), (CarriedVerdict)r.Byte(), r.String(CarriedSync.MaxText), r.UInt64());
}

internal sealed record CarriedUpdate(Guid Character, Guid Visit, string Id, byte[] Snapshot, bool Final)
{
    public void Encode(NetWriter w) => Write(w, measure: false);

    internal int EncodedSize => Write(new NetWriter(), measure: true);

    private int Write(NetWriter w, bool measure)
    {
        w.Guid(Character).Guid(Visit).String(Id);
        if (measure) w.VarUInt((ulong)Snapshot.Length);
        else w.Bytes(Snapshot);
        w.Bool(Final);
        return w.Length + (measure ? Snapshot.Length : 0);
    }

    public static CarriedUpdate Decode(ref NetReader r) => new(r.Guid(), r.Guid(), r.String(64), r.Bytes(), r.Bool());
}

internal sealed record CarriedAck(Guid Character, Guid Visit, string Id)
{
    public void Encode(NetWriter w) => w.Guid(Character).Guid(Visit).String(Id);

    public static CarriedAck Decode(ref NetReader r) => new(r.Guid(), r.Guid(), r.String(64));
}

/// <summary>How a visit's messages reach the player's game: kiln.net's peer (<see cref="CarriedSync"/>), or a test's.</summary>
internal interface ICarriedLink
{
    /// <summary>The player's game is connected and has said which channels it has.</summary>
    bool Ready { get; }

    /// <summary>... and kiln:carried-items is one of them.</summary>
    bool Speaks { get; }

    /// <summary>The largest message this side sends and takes on the channel: kiln.net's limit for it (the
    /// <c>maxMessageBytes</c> network setting; 0: unknown).</summary>
    int MaxBytes { get; }

    bool Send(CarriedHello m);

    bool Send(CarriedResult m);

    bool Send(CarriedUpdate m);
}

/// <summary>A character in game, as the presence scan saw it.</summary>
internal readonly record struct CarriedPresence(EntityId Entity, CharacterKey Key, string Name, bool Local, ICarriedLink? Link);

internal static class CarriedSync
{
    internal const string ChannelName = "kiln:carried-items";
    internal const string ChannelVersion = "1";
    internal const int Format = CarriedSnapshot.Schema;
    internal const int MaxText = 4096;  // a reason text from the other side, read as untrusted input
    private const ushort MsgHello = 1, MsgOffer = 2, MsgResult = 3, MsgUpdate = 4, MsgAck = 5;

    /// <summary>One step of the visits (<see cref="Step"/>) in ms of the world's own time: every limit here is a number of
    /// steps, so of seconds. Not a number of ticks: a server runs more of them in a second than the 25 once counted here.
    /// A world that stood still makes one step after it, not one for every second it missed.</summary>
    internal const double StepMs = 1000;

    /// <summary>Steps a visit waits for the player's offer, and for the world's join pass of the character and its progress
    /// decision after it: the window of player storage's offer (<see cref="StorageOfferWindow"/>, 15 seconds), timed by
    /// the same class.</summary>
    internal const int OfferSteps = (int)(StorageOfferWindow.TimeoutSteps / WindowPerStep);

    /// <summary>What <see cref="StorageOfferWindow"/> counts in one step: its 25 a second.</summary>
    internal const ulong WindowPerStep = 25;

    /// <summary>A hello without an offer goes again every so many steps while the window is open: longer than kiln.net lets a
    /// message wait (2 s), so there is never more than one of a visit's in its queue.</summary>
    internal const int HelloSteps = 3;

    /// <summary>An update not acknowledged goes again (same id) every <see cref="RetrySteps"/>, at most <see cref="MaxTries"/> times.</summary>
    internal const int RetrySteps = 5, MaxTries = 6;

    /// <summary>Steps a closed visit still receives its character's leave save.</summary>
    internal const int LeavingSteps = 120;

    private static NetChannel? _channel;
    private static bool _started;
    private static ulong _steps;
    private static double _sinceStep;  // ms of the world's time since the last step
    private static readonly Dictionary<uint, Visit> Visits = new();
    private static readonly List<Visit> Leaving = new();

    // client side: the visit the server named last
    private static Guid _clientCharacter, _clientVisit;
    private static bool _clientTakesUpdates, _clientDecided;
    private static NetPeer? _clientServer;
    private static (CarriedHello Hello, CarriedCompanion.Reading? Read)? _reply;

    internal sealed class Visit(CarriedPresence p, ulong step)
    {
        /// <summary>The offer's window from the visit's start, and after the offer the window of the join pass and the
        /// visit's progress decision (both <see cref="StorageOfferWindow"/>, on the steps' clock).</summary>
        public readonly StorageOfferWindow Window = new(step * WindowPerStep);
        public StorageOfferWindow? Settling;

        public readonly CharacterKey Key = p.Key;
        public readonly EntityId Entity = p.Entity;
        public readonly string Name = p.Name;
        public readonly bool Local = p.Local;
        public readonly Guid Token = Guid.NewGuid();
        public readonly int Epoch = SavesRuntime.Store.Session;
        public readonly ulong Stamp = VisitStamp(p.Entity, p.Key), PlayerSequence = Players.LastSequence;
        public readonly ulong Started = step;
        public ICarriedLink? Link = p.Link;
        public bool Connected => Local || Link is { Ready: true, Speaks: true };
        /// <summary>A hello went out (it may still have been lost); when the next one is due without an offer; how many went.</summary>
        public bool HelloSent;
        public ulong NextHello;
        public int Hellos;

        public bool Imports = true, ServerHeld;
        public int MaxCharacters;

        /// <summary>The join's carried pairs, and the item refs the join built, by entity id (read once, at the start).</summary>
        public CarriedMap? Join;
        public string JoinWhy = "not read yet";
        public bool WaitingForItems;
        public readonly Dictionary<uint, InstanceItem> Built = [];

        public CarriedCompanion.Reading? LocalRead;
        public bool OfferCame;
        public ulong OfferAt;
        public byte[]? Offer;
        public string? Withheld;

        /// <summary>The id of the snapshot the player's copy is (null: none came, or it does not read).</summary>
        public string? CopyId;

        /// <summary>The largest message the player's game takes on the channel, as its offer said (0: unknown).</summary>
        public int PeerMax;

        /// <summary>Why this world's last snapshot could not go to the player (null: nothing stops it): over the message
        /// limit of the connection.</summary>
        public string? Blocked;

        public bool Decided, Older, TimedOut, Participates;

        /// <summary>Decided while kiln.items had read no join of the character, and with no copy from the player: a brand-new
        /// character's join comes only with its first world save (<see cref="LateJoin"/>).</summary>
        public bool AwaitsJoin;
        public CarriedVerdict Verdict = CarriedVerdict.Missing;
        public string Reason = "";

        /// <summary>What went to the player's copy last, and what it acknowledged.</summary>
        public CarriedSnapshot? Sending;
        public string? AckedId;
        public int Tries;
        public ulong NextTry, LeavingUntil;
        public bool Closed;

        public override string ToString() => $"{Name} character {Key}";
    }

    /// <summary>Counters for the log and the admin command.</summary>
    internal static long Imports, Parked, Refused, Updates, Acks;

    internal static void EnsureStarted()
    {
        if (_started) return;
        _started = true;
        SavesRuntime.Store.Carried.Published = Published;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // the channel and the tick are Kiln's, not the calling mod's
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            if (Network.Available)
                _channel = Network.Channel(ChannelName, ChannelVersion, required: false)  // kiln.net's own message limit
                    .Register<CarriedHello>(MsgHello, static (m, w) => m.Encode(w), static (ref NetReader r) => CarriedHello.Decode(ref r), OnHello, NetDirection.ToClient)
                    .Register<CarriedOffer>(MsgOffer, static (m, w) => m.Encode(w), static (ref NetReader r) => CarriedOffer.Decode(ref r), OnOffer, NetDirection.ToServer)
                    .Register<CarriedResult>(MsgResult, static (m, w) => m.Encode(w), static (ref NetReader r) => CarriedResult.Decode(ref r), OnResult, NetDirection.ToClient)
                    .Register<CarriedUpdate>(MsgUpdate, static (m, w) => m.Encode(w), static (ref NetReader r) => CarriedUpdate.Decode(ref r), OnUpdate, NetDirection.ToClient)
                    .Register<CarriedAck>(MsgAck, static (m, w) => m.Encode(w), static (ref NetReader r) => CarriedAck.Decode(ref r), OnAck, NetDirection.ToServer);
            ServiceTick.Add("carried items", Tick);
            Events.On<PlayerLeftEvent>(OnPlayerLeft, EventPriority.Monitor);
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

    /// <summary>The test kit: a fresh process.</summary>
    internal static void ResetForTests()
    {
        Visits.Clear();
        Leaving.Clear();
        _steps = 0;
        _sinceStep = 0;
        _clientCharacter = _clientVisit = Guid.Empty;
        _clientTakesUpdates = false;
        _clientDecided = false;
        _clientServer = null;
        DropOffer();
        Imports = Parked = Refused = Updates = Acks = 0;
        CarriedCompanion.ResetForTests();
        SavesRuntime.Store.Carried.Published = Published;
    }

    // ---------------------------------------------------------------------------------------------- server side ----

    private static void Tick(in TickInfo tick)
    {
        if (_channel is { } channel)
        {
            if (_reply is not null) SendOffer(channel.MaxMessageBytes, offer => channel.ReachesServer && channel.SendToServer(offer));
            foreach (var ack in ClientAcks())
                if (_clientServer is not null && _clientServer == Network.Server) channel.SendToServer(ack);
        }
        if (!StepDue(tick.WallDeltaMs))
        {
            // Finish a hosted read on the next tick without advancing the one-second visit clocks.
            foreach (var v in Visits.Values)
                if (v.LocalRead?.Result is not null && Lifecycle.IsServerRunning && Players.Available && SavesRuntime.WorldDataReady)
                    TryAdvance(v);
            return;
        }
        if (Lifecycle.IsServerRunning && Players.Available && SavesRuntime.WorldDataReady) Step(Present());
    }

    /// <summary>Whether the world's time since the last step, with <paramref name="ms"/> more, makes one.</summary>
    internal static bool StepDue(double ms)
    {
        if (!(ms > 0) || !double.IsFinite(ms)) return false;
        _sinceStep += ms;
        if (_sinceStep < StepMs) return false;
        _sinceStep = _sinceStep >= 2 * StepMs ? 0 : _sinceStep - StepMs;
        return true;
    }

    /// <summary>The visits now: CharacterSync's sessions, who is in game as which character, hosted-local or server-owned, as
    /// it decided them (one rule for both). A remote player's messages go to its kiln.net peer.</summary>
    internal static List<CarriedPresence> Present()
    {
        var present = new List<CarriedPresence>();
        foreach (var (entity, key, name, local, _) in CharacterSync.Visits())
        {
            if (entity.IsNone || key.IsNone || key.IsAccountOnly) continue;
            present.Add(new CarriedPresence(entity, key, name, local, local || _channel is null ? null : new PeerLink(_channel, entity, key.Account, Network.PeerOf(entity))));
        }
        return present;
    }

    /// <summary>One step of every visit (about once a second): who is in game, hellos, admissions, timeouts, retries.</summary>
    internal static void Step(IReadOnlyList<CarriedPresence> present)
    {
        _steps++;
        var seen = new HashSet<uint>();
        foreach (var p in present)
        {
            seen.Add(p.Entity.Value);
            if (Visits.TryGetValue(p.Entity.Value, out var v))
            {
                if (v.Key == p.Key && v.Local == p.Local && Current(v) &&
                    !(v.HelloSent && !v.Decided && v.Link is PeerLink bound && p.Link is PeerLink next && !bound.SameConnection(next)))
                {
                    if (!v.HelloSent) v.Link = p.Link ?? v.Link;
                    continue;
                }
                Close(v);
                Visits.Remove(p.Entity.Value);
            }
            // CharacterSync's last scan can still list a player who has already left (the two ticks no longer share a counter).
            if (VisitStamp(p.Entity, p.Key) == 0) continue;
            Leaving.RemoveAll(l => l.Key == p.Key || l.Entity == p.Entity);
            Begin(Visits[p.Entity.Value] = new Visit(p, _steps));
        }
        foreach (var gone in Visits.Keys.Where(e => !seen.Contains(e)).ToArray())
        {
            Close(Visits[gone]);
            Visits.Remove(gone);
        }
        Leaving.RemoveAll(l => _steps > l.LeavingUntil || Visits.ContainsKey(l.Entity.Value) || Visits.Values.Any(v => v.Key == l.Key));
        foreach (var landed in CarriedCompanion.Landed()) Landed(landed.Id, landed.SnapshotId, landed.Ok);
        foreach (var v in Visits.Values) TryAdvance(v);
        foreach (var v in Leaving) Retry(v);
    }

    private static void TryAdvance(Visit v)
    {
        try { Advance(v); }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or ArgumentException or KilnUnavailableException)
        {
            Decide(v, CarriedVerdict.Refused, $"the visit failed here: {e.Message}", participates: false);
        }
    }

    private static void Begin(Visit v)
    {
        var store = SavesRuntime.Store;
        var settings = CharacterSettings.Load();
        v.MaxCharacters = settings.MaxCharactersPerAccount;  // also for a visit that makes no snapshot (DecidedVisits)
        if (ServerCharacters.Enabled)
        {
            v.ServerHeld = true;
            Decide(v, CarriedVerdict.Missing, "server-held characters keep carried values on this server: nothing travels", participates: false);
            return;
        }
        if (store.Storage.Native is not { } native)
        {
            Decide(v, CarriedVerdict.Missing, "kiln.items' player-storage persistence is not bound here: nothing travels", participates: false);
            return;
        }
        if (native.CarriedPairsOff is { } off)
        {
            v.JoinWhy = off;
            Decide(v, CarriedVerdict.Missing, $"nothing travels: {off}", participates: false);
            return;
        }
        v.Imports = settings.ImportProgress;
        SavesRuntime.Log(LogLevel.Info, $"carried: {v} in game{(v.Local ? " (this machine's player)" : "")}; " +
                                        $"imports {(v.Imports ? "allowed" : "refused here")}");
    }

    /// <summary>The join's carried pairs and the item entities the join built, read while kiln.items still holds the map.</summary>
    private static void ReadJoin(Visit v)
    {
        if (v.Join is not null || SavesRuntime.Store.Storage.Native is not { } native) return;
        var map = native.CarriedJoin(v.Entity, out var why);
        if (map is null)
        {
            v.JoinWhy = why;
            return;
        }
        if (map.Character != v.Key.Id || map.Account != v.Key.Account)
        {
            v.JoinWhy = "the join's carried pairs are of another character";
            return;
        }
        if (!map.Complete)
        {
            v.JoinWhy = CarriedMap.ReasonText(map.Reason);
            return;
        }
        if (SavesRuntime.Store.Instances.World is not { } world) return;
        // Extra storage may still be waiting for the progress offer. Only the player's physical inventory
        // participates, and an uninitialized list is no evidence of a missing item.
        var items = world is StorageInstanceWorld storage
            ? storage.ReadPhysical(v.Entity, out var initialized)
            : world.ReadHolder(v.Entity, out initialized);
        v.WaitingForItems = !initialized;
        if (!initialized) return;
        v.Join = map;
        v.JoinWhy = "";
        var wanted = map.Pairs.Where(p => p.Entity != 0).Select(p => p.Entity).ToHashSet();
        foreach (var item in items)
            if (wanted.Contains(item.Ref.Entity.Id.Value)) v.Built[item.Ref.Entity.Id.Value] = item;
    }

    private static void Advance(Visit v)
    {
        if (!Current(v)) return;
        if (v.Decided)
        {
            LateJoin(v);
            Retry(v);
            return;
        }
        ReadJoin(v);
        if (v.Local)
        {
            if (!v.OfferCame) LocalOffer(v);
        }
        else if (v.Link is { Ready: true } link)
        {
            if (!link.Speaks)
            {
                v.Older = true;
                Decide(v, CarriedVerdict.Missing, "the player's game has no Kiln with carried item data (none, or an older one): nothing comes from it " +
                                                  "and nothing is sent to it", participates: false);
                return;
            }
            if (!v.OfferCame && (!v.HelloSent || _steps >= v.NextHello) && _steps - v.Started < OfferSteps)
            {
                // Sent says it was accepted, not that it arrived: asked again until the offer is here.
                var asked = v.HelloSent;
                v.HelloSent = true;  // loopback may answer in Send
                if (link.Send(new CarriedHello(v.Key.Id, v.Token, Format, link.MaxBytes, v.Imports)))
                {
                    v.Hellos++;
                    v.NextHello = _steps + HelloSteps;
                }
                else v.HelloSent = asked;
            }
        }
        if (v.OfferCame)
        {
            v.Settling ??= new StorageOfferWindow(v.OfferAt * WindowPerStep);
            var matched = SavesRuntime.Store.Instances.JoinMatched(v.Key, v.Entity, v.Stamp);
            // a mod may refuse the visit's progress import (CharacterImportingEvent): its carried values wait for that answer
            var progress = CharacterSync.ProgressGate(v.Entity, v.Key, out _);
            if (matched && !v.WaitingForItems && progress != CharacterSync.Progress.Waiting && Current(v))
            {
                if (!v.Connected)
                {
                    Decide(v, CarriedVerdict.Refused, "the connection that offered the copy is no longer available", participates: false);
                    return;
                }
                // Every verdict can keep an offer. A parked handler may claim it as soon as it is told.
                var instances = SavesRuntime.Store.Instances;
                instances.BeginPass();
                try { Admit(v); }
                finally { instances.EndPass(); }
                return;
            }
            if (v.Settling.Poll(_steps * WindowPerStep, vanilla: false))
                Decide(v, CarriedVerdict.Missing, (matched
                        ? "the player's progress offer did not come in time (a mod may refuse the visit's import)"
                        : "the world's own records of the character were not matched to its items in time") +
                    ": the player's copy is not taken and stays as it is", participates: false, timedOut: true);
            return;
        }
        if (v.Window.Poll(_steps * WindowPerStep, vanilla: false))
            Decide(v, CarriedVerdict.Missing, $"no answer from the player's Kiln within {OfferSteps} seconds{(v.Hellos > 1 ? $" (asked {v.Hellos} times)" : "")}: " +
                                              "nothing is taken, nothing is sent this visit", participates: false, timedOut: true);
    }

    /// <summary>kiln.items joins a certain new character from its first world save, with an empty and complete carried join:
    /// it brought nothing, so a visit that brought no copy takes part from then on. Looked up at each visit step and at a
    /// capture's staging (that save captures the character too). A login kiln.items cannot tell is new never gets such a join.</summary>
    private static void LateJoin(Visit v)
    {
        if (!v.AwaitsJoin || SavesRuntime.Store.Storage.Native?.CarriedJoin(v.Entity, out _) is not { Complete: true, Pairs.Count: 0 } join ||
            join.Character != v.Key.Id || join.Account != v.Key.Account) return;
        v.AwaitsJoin = false;
        v.Join = join;
        v.JoinWhy = "";
        v.Participates = true;
        v.Verdict = CarriedVerdict.Missing;
        v.Reason = "a new character, joined at its first world save: it brought no carried values";
        SavesRuntime.Log(LogLevel.Info, $"carried: {v}: {v.Reason}");
        if (!v.Local && v.Connected && v.Link is { } link)
            link.Send(new CarriedResult(v.Key.Id, v.Token, v.Verdict, CarriedResult.WireReason(v.Reason, Limit(v)),
                SavesRuntime.Store.Carried.RecordOf(v.Key).Ledger.LastRevision));
    }

    private static void LocalOffer(Visit v)
    {
        CarriedCompanion.Read? file = null;
        if (v.Imports && CharacterSync.ProgressGate(v.Entity, v.Key, out _) != CharacterSync.Progress.Vetoed)
        {
            v.LocalRead ??= CarriedCompanion.LoadLater(v.Key.Id);
            file = v.LocalRead.Result;
            if (file is null) return;
        }
        if (!v.Window.Offer()) return;
        v.LocalRead = null;
        v.OfferCame = true;
        v.OfferAt = _steps;
        switch (file?.State)
        {
            case CarriedCompanion.State.Ok:
                v.Offer = file.Bytes;
                break;
            case CarriedCompanion.State.Unknown:
            case CarriedCompanion.State.Damaged:
                v.Withheld = file.Why;
                break;
        }
    }

    /// <summary>A visit's offer is decided here (tick thread): validated whole, against this world's ledger, the join's pairs
    /// and the live items now.</summary>
    private static void Admit(Visit v)
    {
        var store = SavesRuntime.Store.Carried;
        if (v.Withheld is { } kept)
        {
            Decide(v, CarriedVerdict.Missing, $"the player's Kiln kept its copy back ({kept}): it stays as it is, nothing is sent", participates: false);
            return;
        }
        if (!v.Imports)
        {
            Decide(v, CarriedVerdict.Refused, "this world takes no carried data from players (importProgress in kiln/config/characters.json): " +
                                              "the player's copy stays as it is", participates: false);
            return;
        }
        if (CharacterSync.ProgressGate(v.Entity, v.Key, out var vetoed) == CharacterSync.Progress.Vetoed)
        {
            Decide(v, CarriedVerdict.Refused, $"a mod refused this visit's progress import ({vetoed}): no carried values are taken in it; the player's " +
                                              "copy stays as it is", participates: false);
            return;
        }
        var record = store.RecordOf(v.Key);
        if (record.Unreadable is not null || !store.OffersIntact(v.Key, record))
        {
            Decide(v, CarriedVerdict.Refused, "this world's record of the character is unreadable: nothing is taken or sent for it", participates: false);
            return;
        }
        if (!store.HasRoomForCharacter(v.Key, v.MaxCharacters))
        {
            Decide(v, CarriedVerdict.Refused, $"this account already has {v.MaxCharacters} characters with carried items here", participates: false);
            return;
        }
        if (v.Offer is not { } bytes)
        {
            if (v.Join is null)
            {
                // no join read at all (a saved character has one from its login): it may be a new character's, still to come
                var awaits = SavesRuntime.Store.Storage.Native?.CharacterOf(v.Entity) is null;
                if (awaits)
                    Decide(v, CarriedVerdict.Missing, "no join of the character was read here yet: a brand-new character gets one with its first " +
                                                      "world save, and its carried values travel from then on", participates: false);
                else Decide(v, CarriedVerdict.Refused, $"the join has no complete carried pairs ({v.JoinWhy})", participates: false);
                v.AwaitsJoin = awaits;
                return;
            }
            Decide(v, CarriedVerdict.Missing, "the player has no carried values yet", participates: true);
            return;
        }
        var snapshot = CarriedCodec.Decode(bytes, v.Key.Id, out var why, out var unknown);
        if (snapshot is null)
        {
            // a copy of another format is the player's newer Kiln's: never replaced; a broken one is replaced once it is kept here
            // (and in the player's .prev); one this world cannot keep stays the player's
            if (Keep(v, bytes, null, 0, why) is { } notKept) Decide(v, CarriedVerdict.Refused, $"the player's copy is not taken: {why}; {notKept}", participates: false);
            else Decide(v, unknown ? CarriedVerdict.Parked : CarriedVerdict.Refused, $"the player's copy is not taken: {why}", participates: !unknown);
            return;
        }
        v.CopyId = snapshot.Id;
        var settled = record.Ledger.Settled(snapshot.Id);
        if (v.Join is not { } join)
        {
            var reason = $"the player's copy is kept, not taken: kiln.items gave no carried pairs of the join ({v.JoinWhy})";
            if (settled) Decide(v, CarriedVerdict.Stale, $"the player's copy is not taken: its offer was claimed or discarded here before, and kiln.items gave " +
                                                         $"no carried pairs of the join ({v.JoinWhy})", participates: false);
            else Decide(v, CarriedVerdict.Parked, Keep(v, bytes, snapshot.Entries, snapshot.Revision, $"no carried pairs of the join: {v.JoinWhy}",
                own: record.Ledger.Had(snapshot.Id)) is { } nk ? $"{reason}; {nk}" : reason, participates: false);
            return;
        }
        var d = record.Ledger.Decide(snapshot, v.Key.Id, join.Witness);
        switch (d.Verdict)
        {
            case CarriedVerdict.Same:
                v.AckedId = snapshot.Id;  // the player's copy is this world's last already
                record.Ledger.Began(snapshot.Id);
                Decide(v, CarriedVerdict.Same, d.Reason, participates: true, revision: snapshot.Revision);
                return;
            case CarriedVerdict.Accept when (record.ChangedHere ?? SavesRuntime.Store.Instances.CarriedPast(join, v.Key, record.Last, record.Made)) is { } changed:
            {
                // this world changed the values after the snapshot the player's copy descends from: two branches, both kept
                var reason = $"this world changed the character's carried values after its last snapshot ({changed}): the player's copy is kept here, " +
                             "not taken over them, and stays theirs";
                var nk = Keep(v, bytes, snapshot.Entries, snapshot.Revision, reason);
                Decide(v, CarriedVerdict.Parked, nk is null ? reason : $"{reason}; {nk}", participates: false);
                return;
            }
            case CarriedVerdict.Accept:
                Accept(v, snapshot, bytes, join, record);
                return;
            case CarriedVerdict.Stale or CarriedVerdict.Parked when settled:
                // somebody decided about this copy here: it is not asked again, and this world's values replace it
                record.Ledger.Began(snapshot.Id);
                Decide(v, CarriedVerdict.Stale, d.Reason, participates: true);
                return;
            case CarriedVerdict.Stale or CarriedVerdict.Parked when record.Ledger.Had(snapshot.Id):
            {
                // This world's own snapshot came back: its last update never arrived, or the character played where Kiln is not.
                // This can happen at any visit. The values here are that one's or later: delivery goes on, kept or not.
                record.Ledger.Began(snapshot.Id);
                var nk = Keep(v, bytes, snapshot.Entries, snapshot.Revision, d.Reason, own: true);
                Decide(v, d.Verdict, nk is null ? d.Reason : $"{d.Reason}; {nk}", participates: true);
                return;
            }
            case CarriedVerdict.Stale:
            {
                // this world's lineage replaces the player's older copy only once that copy is kept here
                var nk = Keep(v, bytes, snapshot.Entries, snapshot.Revision, d.Reason);
                Decide(v, CarriedVerdict.Stale, nk is null ? d.Reason : $"{d.Reason}; {nk}", participates: nk is null);
                return;
            }
            case CarriedVerdict.Parked:
            {
                var nk = Keep(v, bytes, snapshot.Entries, snapshot.Revision, d.Reason);
                // a snapshot of another inventory than the character's save is no longer the player's (it can never attach): this world's
                // replaces it once it is kept here; a conflict of two lineages leaves the player's copy alone (both are kept)
                Decide(v, CarriedVerdict.Parked, nk is null ? d.Reason : $"{d.Reason}; {nk}", participates: nk is null && snapshot.Witness != join.Witness);
                return;
            }
            default:
            {
                var nk = Keep(v, bytes, snapshot.Entries, snapshot.Revision, d.Reason);
                Decide(v, d.Verdict, nk is null ? d.Reason : $"{d.Reason}; {nk}", participates: false);
                return;
            }
        }
    }

    /// <summary>Keeps (part of) the visit's offer here (CarriedStore.Park). Null when it is kept, else why not: then the
    /// player's copy must stay theirs (the visit takes no updates), unless the offer is this world's <paramref name="own"/>.</summary>
    private static string? Keep(Visit v, byte[] bytes, IReadOnlyList<CarriedEntry>? entries, ulong revision, string reason, bool partial = false,
        bool own = false)
    {
        var kept = SavesRuntime.Store.Carried.Park(v.Key, bytes, entries, revision, reason, Source(v), partial, own, v.CopyId);
        return kept.Kept ? null : own ? $"no copy of it is kept ({kept.Why})" : $"it is not kept here ({kept.Why}): the player's copy stays theirs";
    }

    /// <summary>The offer <paramref name="character"/>'s visit brought was claimed or discarded while the visit lasts. Nothing keeps
    /// this world's values from the player's copy any more: the next save replaces it.</summary>
    internal static void Settled(CharacterKey character, string snapshot)
    {
        foreach (var v in Visits.Values)
        {
            if (v.Key != character || v.CopyId != snapshot || !v.Decided || v.Participates || v.Older || v.ServerHeld || v.Join is null) continue;
            v.Participates = true;
            v.Reason = "the copy the player brought was kept here and is claimed or discarded now: the next save replaces it";
            SavesRuntime.Log(LogLevel.Info, $"carried: {v}: {v.Reason}");
        }
    }

    private static string Source(Visit v) => v.Local ? "this machine's player" : $"player {v.Name}";

    private static void Accept(Visit v, CarriedSnapshot snapshot, byte[] bytes, CarriedMap join, CarriedStore.Record record)
    {
        var store = SavesRuntime.Store;
        var (attach, left) = CarriedPairing.Attach(join, snapshot);
        // the live checks: the item entity the join built is still there, still the player's and still that item
        var proven = new List<(InstanceItem Item, List<CarriedEntry> Entries)>();
        foreach (var group in attach.GroupBy(a => a.Entity))
        {
            var entries = group.Select(a => a.Entry).ToList();
            InstanceItem? now = v.Built.TryGetValue(group.Key, out var built) ? store.Instances.World?.Read(built.Ref) : null;
            string? why = now is not { } item ? (built.Ref.Entity.Id.Value == 0 ? "the join's item entity was not among the player's items" : "its item is gone")
                : item.Place.Holder != v.Entity ? "its item is no longer in the player's inventory"
                : item.Fields.Item.Value != entries[0].Item ? "its item is another item now"
                : null;
            if (why is null) proven.Add((now!.Value, entries));
            else left.AddRange(entries.Select(e => (e, why)));
        }
        var candidates = proven.SelectMany(p => p.Entries.Select(e => new CarriedItemValue(p.Item.Ref, e.Mod, e.Key, e.Json))).ToList();
        var (display, source) = Names(v);
        if (Events.HasSubscribers<CarriedItemsImportingEvent>())
        {
            var ev = new CarriedItemsImportingEvent(v.Key, v.Entity, display, source, snapshot.Revision, record.Ledger.LastRevision, candidates);
            Events.Post(ev);
            if (ev.Canceled && Current(v) && v.Connected)
            {
                var refused = $"a mod refused the import: {ev.Reason}";
                Decide(v, CarriedVerdict.Parked, Keep(v, bytes, snapshot.Entries, snapshot.Revision, refused) is { } nk
                    ? $"{refused}; {nk}" : $"{refused}; the player's copy is kept here and stays as it is", participates: false);
                return;
            }
        }
        if (!Current(v) || !v.Connected)
        {
            Decide(v, CarriedVerdict.Refused, "the character or connection changed during import", participates: false);
            return;
        }
        // A handler can move or retire the item. Check the stamped ref again before applying even a removal.
        // What cannot go on its item must be kept here, or nothing is taken.
        var put = new List<(InstanceItem Item, List<CarriedEntry> Entries, HashSet<(string Mod, string Key)> Listed, (CarriedPlace, uint) Place)>();
        foreach (var (item, entries) in proven)
        {
            if (store.Instances.World?.Read(item.Ref) is not { } checkedItem || checkedItem.Place.Holder != v.Entity ||
                checkedItem.Fields.Item != item.Fields.Item || checkedItem.Place.FlatSlot >= PlayerStorageStore.BandBase)
            {
                left.AddRange(entries.Select(e => (e, "item changed during the import decision")));
                continue;
            }
            var ok = new List<CarriedEntry>();
            foreach (var e in entries)
                if (store.Instances.CarriedPutRefusal(item.Ref, e.Mod, e.Key, e.Json) is { } why) left.Add((e, why));
                else ok.Add(e);
            put.Add((item, ok, entries.Select(e => (e.Mod, e.Key)).ToHashSet(), (entries[0].Place, entries[0].Index)));
        }
        if (left.Count > 0 && Keep(v, bytes, left.Select(l => l.Entry).ToList(), snapshot.Revision, $"{left.Count} value(s) not attached: " +
                string.Join("; ", left.Take(8).Select(l => $"{l.Entry}: {l.Why}")) + (left.Count > 8 ? "; ..." : ""), partial: left.Count != snapshot.Entries.Count) is { } notKept)
        {
            Decide(v, CarriedVerdict.Refused, $"{left.Count} of its value(s) cannot go on their items and {notKept}; nothing of it is taken", participates: false);
            return;
        }
        var applied = new List<CarriedItemValue>();
        foreach (var (item, entries, listed, _) in put)
        {
            foreach (var e in entries)
            {
                if (store.Instances.PutCarried(item.Ref, e.Mod, e.Key, e.Json) is { } why)
                    SavesRuntime.Log(LogLevel.Warn, $"carried: {v}: {e} was checked and still not attached: {why}");
                else applied.Add(new CarriedItemValue(item.Ref, e.Mod, e.Key, e.Json));
            }
            foreach (var (mod, key) in store.Instances.CarriedKeysOf(item.Ref).ToArray())
                if (!listed.Contains((mod, key))) store.Instances.PutCarried(item.Ref, mod, key, null);
        }
        // a proven item the snapshot lists nothing for carries nothing now (it was removed where the character was)
        var listedPlaces = snapshot.Entries.Select(e => (e.Place, e.Index)).ToHashSet();
        foreach (var pair in join.Pairs)
        {
            if (pair.Ambiguous || pair.Entity == 0 || listedPlaces.Contains((pair.Place, pair.Index))) continue;
            if (!v.Built.TryGetValue(pair.Entity, out var built) || store.Instances.World?.Read(built.Ref) is not { } now || now.Place.Holder != v.Entity ||
                now.Fields.Item.Value != pair.Item || now.Place.FlatSlot >= PlayerStorageStore.BandBase) continue;
            foreach (var (mod, key) in store.Instances.CarriedKeysOf(built.Ref).ToArray()) store.Instances.PutCarried(built.Ref, mod, key, null);
        }
        // the items the snapshot's values went onto: only they hold them here from now on (InstanceStore.CarriedPast)
        var made = new Dictionary<(CarriedPlace, uint), string>();
        foreach (var (item, _, _, place) in put)
            if (store.Instances.CarriedRecordOf(item.Ref.Entity.Id.Value) is { } id) made[place] = id;
        store.Instances.SetAsideSupersededCarried(v.Key, snapshot.Id);
        store.Carried.Took(v.Key, snapshot, made);
        Imports++;
        v.AckedId = snapshot.Id;  // the player's copy is this snapshot
        var taken = $"taken: revision {snapshot.Revision}, {snapshot.Entries.Count} value(s)";
        Decide(v, CarriedVerdict.Accept, left.Count == 0 ? taken : $"{taken}; {left.Count} value(s) kept here, not attached", participates: true,
            revision: snapshot.Revision);
        if (Events.HasSubscribers<CarriedItemsImportedEvent>())
            Events.Post(new CarriedItemsImportedEvent(v.Key, v.Entity, display, source, snapshot.Revision, applied, left.Count));
    }

    private static (string Name, DisplayNameSource Source) Names(Visit v) =>
        string.IsNullOrWhiteSpace(v.Name) ? ($"Carried item data of character {v.Key.Text}", DisplayNameSource.Derived)
            : ($"Carried item data of {v.Name}", DisplayNameSource.Game);

    private static void Decide(Visit v, CarriedVerdict verdict, string reason, bool participates, bool timedOut = false, ulong? revision = null)
    {
        v.Decided = true;
        v.AwaitsJoin = false;  // also when the late join itself failed: said once, not at every step
        if (v.LocalRead is { } pending) pending.Canceled = true;
        v.LocalRead = null;
        v.Offer = null;
        v.Built.Clear();
        v.Verdict = verdict;
        v.Reason = reason;
        v.Participates = participates && !v.Older && !v.ServerHeld;
        v.TimedOut = timedOut;
        // This world goes on from its own last snapshot, whatever the player brought. Another world may have taken that one.
        if (verdict != CarriedVerdict.Accept && !v.ServerHeld && SavesRuntime.Store.Carried.RecordOf(v.Key).Ledger is { LastId: { } last } ledger)
            ledger.Began(last);
        if (verdict is CarriedVerdict.Parked or CarriedVerdict.Stale) Parked++;
        if (verdict == CarriedVerdict.Refused) Refused++;
        var level = verdict is CarriedVerdict.Accept or CarriedVerdict.Same or CarriedVerdict.Missing ? LogLevel.Info : LogLevel.Warn;
        SavesRuntime.Log(level, $"carried: {v}: {verdict}: {reason}{(v.Participates ? "" : " (no updates this visit)")}");
        if (!v.Local && v.HelloSent && v.Connected && v.Link is { } link)
            link.Send(new CarriedResult(v.Key.Id, v.Token, verdict, CarriedResult.WireReason(reason, Limit(v)),
                revision ?? SavesRuntime.Store.Carried.RecordOf(v.Key).Ledger.LastRevision));

    }

    // The leave save can run before the next presence scan. The live PlayerRef has already lost
    // its stamp, but kiln.players sends the last in-game snapshot with the departure.
    private static void OnPlayerLeft(PlayerLeftEvent e)
    {
        var p = e.Player;
        if (!p.InGame || VisitOf(p.Entity) is not { } v || v.Epoch != SavesRuntime.Store.Session ||
            e.Sequence <= v.PlayerSequence || PlayerIdentity.StampOf(p) != v.Stamp ||
            (p.AccountId != 0 && p.AccountId != v.Key.Account)) return;
        Visits.Remove(v.Entity.Value);
        Close(v);
    }

    /// <summary>The character left: a decided visit stays for its leave save (staged, and sent when it takes updates).</summary>
    private static void Close(Visit v)
    {
        v.Closed = true;
        if (v.LocalRead is { } pending) pending.Canceled = true;
        v.LocalRead = null;
        Leaving.RemoveAll(l => l.Key == v.Key);
        if (!v.Decided)
        {
            SavesRuntime.Log(LogLevel.Info, $"carried: {v} left before its copy was decided: nothing was taken, its leave save makes no snapshot");
            return;
        }
        v.LeavingUntil = _steps + LeavingSteps;
        Leaving.Add(v);
    }

    // A character may already have returned between scans, even after a confirmed departure.
    // At hosted shutdown the original player can still be listed while the last save drains.
    private static bool CanFinishSave(Visit v)
    {
        if (!v.Closed) return Current(v);
        if (v.Epoch != SavesRuntime.Store.Session || SavesRuntime.Store.Instances.World is not { } world) return false;
        try
        {
            foreach (var (entity, key, stamp) in world.PlayersInGame())
            {
                if (entity != v.Entity && key != v.Key) continue;
                if (entity != v.Entity || key != v.Key || stamp != v.Stamp) return false;
            }
            return true;
        }
        catch (KilnUnavailableException) { return false; }
    }

    /// <summary>A snapshot of <paramref name="character"/> is on disk with its world file (CarriedStore.Published): it goes
    /// only to the visit that made it, including its leave save.</summary>
    private static void Published(CharacterKey character, Guid visit, CarriedSnapshot snapshot)
    {
        foreach (var v in Visits.Values.Concat(Leaving))
            if (v.Token == visit && v.Key == character && v.Decided && v.Participates && CanFinishSave(v)) Deliver(v, snapshot);
    }

    private static void Deliver(Visit v, CarriedSnapshot snapshot)
    {
        if (v.AckedId == snapshot.Id || (v.Sending is { } s && s.Id == snapshot.Id)) return;
        if (SavesRuntime.Store.Carried.HoldsDelivery(v.Key))
        {
            // an offer kept here is not on disk yet: the player's copy is replaced only once it is (the next published save)
            SavesRuntime.Log(LogLevel.Info, $"carried: {v}: snapshot {snapshot.Id[..12]} waits until the offer kept here is saved");
            return;
        }
        v.Sending = snapshot;
        v.Tries = 0;
        Send(v);
    }

    private static void Send(Visit v)
    {
        if (v.Sending is not { } s) return;
        v.Tries++;
        v.NextTry = _steps + RetrySteps;
        var bytes = CarriedCodec.Encode(s);
        Updates++;
        if (v.Local)
        {
            CarriedCompanion.WriteLater(v.Key.Id, bytes, s.Id, SavesRuntime.WorldId);
            return;
        }
        var update = new CarriedUpdate(v.Key.Id, v.Token, s.Id, bytes, v.Closed);
        if (Limit(v) is > 0 and var limit && update.EncodedSize is var size && size > limit)
        {
            // the connection carries no message this big (kiln.net's maxMessageBytes on this world or the player's game)
            v.Blocked = $"this world's snapshot {s.Id[..12]} is {size} bytes as a message, over the {limit}-byte kiln.net message limit " +
                        "between this world and the player (maxMessageBytes in the network settings): this world keeps it, the player's copy " +
                        "stays as it is";
            v.Sending = null;
            SavesRuntime.Log(LogLevel.Warn, $"carried: {v}: {v.Blocked}");
            return;
        }
        v.Blocked = null;
        var sent = v.Link is { } link && link.Send(update);
        if (!sent)
            SavesRuntime.Log(LogLevel.Warn, $"carried: {v}: snapshot {s.Id[..12]} could not be sent (try {v.Tries} of {MaxTries}); this world keeps it");
        else if (v.Closed)  // the leave save's: the player's connection ends soon after, so kiln.log says what went and what arrived
            SavesRuntime.Log(LogLevel.Info, $"carried: {v}: snapshot {s.Id[..12]} of the leave sent (try {v.Tries} of {MaxTries})");
    }

    /// <summary>The largest message both ends of the visit's connection take (0: unknown).</summary>
    private static int Limit(Visit v)
    {
        var own = v.Link?.MaxBytes ?? 0;
        return own > 0 && v.PeerMax > 0 ? Math.Min(own, v.PeerMax) : Math.Max(own, v.PeerMax);
    }

    private static void Retry(Visit v)
    {
        if (v.Sending is not { } s || v.AckedId == s.Id || v.Local) return;
        if (_steps < v.NextTry || (v.Closed && !CanFinishSave(v))) return;
        if (v.Tries >= MaxTries)
        {
            if (v.Tries == MaxTries)
            {
                v.Tries++;
                SavesRuntime.Log(LogLevel.Warn, $"carried: {v}: snapshot {s.Id[..12]} was not acknowledged after {MaxTries} tries: the next save sends again");
                v.Sending = null;
            }
            return;
        }
        Send(v);
    }

    private static void Landed(Guid character, string snapshotId, bool ok)
    {
        foreach (var v in Visits.Values.Concat(Leaving))
        {
            if (!v.Local || v.Key.Id != character || v.Sending?.Id != snapshotId) continue;
            if (ok)
            {
                v.AckedId = snapshotId;
                Acks++;
            }
            else v.Sending = null;  // CarriedCompanion retries it at the next save and close; the next publish sends again
        }
    }

    /// <summary>The player's Kiln acknowledged an update (on its disk). Only the visit's own peer, character, token and the
    /// id last sent count.</summary>
    internal static void Ack(EntityId from, CarriedAck m)
    {
        foreach (var v in Visits.Values.Concat(Leaving))
        {
            if (v.Entity != from || v.Local || v.Key.Id != m.Character || v.Token != m.Visit) continue;
            if (v.Sending?.Id != m.Id) return;
            if (v.Closed && v.AckedId != m.Id) SavesRuntime.Log(LogLevel.Info, $"carried: {v}: snapshot {m.Id[..12]} of the leave is the player's copy now");
            v.AckedId = m.Id;
            Acks++;
            return;
        }
    }

    /// <summary>The player's Kiln answered the hello. Only the visit's own peer, character and token, once, before it was decided.</summary>
    internal static void Offered(EntityId from, CarriedOffer m)
    {
        if (!Visits.TryGetValue(from.Value, out var v) || v.Local || v.Key.Id != m.Character || v.Token != m.Visit || !Current(v)) return;
        if (v.Decided || v.OfferCame || !v.HelloSent || !v.Window.Offer()) return;  // late, again, or never asked: ignored
        v.OfferCame = true;
        v.OfferAt = _steps;
        v.PeerMax = Math.Max(0, m.MaxBytes);
        if (m.Format != Format) v.Withheld = $"format {m.Format} is not this world's {Format}";
        else
        {
            v.Offer = m.Snapshot;
            v.Withheld = m.Withheld is null ? null : m.Withheld.Length > 200 ? m.Withheld[..200] : m.Withheld;
        }
    }

    /// <summary>A save is coming: a hosted player's writes still waiting go again (also on a world's close).</summary>
    internal static void OnWorldSaving() => CarriedCompanion.RetryPending();

    /// <summary>A hosted world closed after its save: the next world starts over. Its last published snapshot was written
    /// (or queued) before this; the writer drains it at the close.</summary>
    internal static void OnWorldClosing()
    {
        foreach (var v in Visits.Values) Close(v);
        Visits.Clear();
        CarriedCompanion.RetryPending();
    }

    // Only after the world's event queue and final staging have drained.
    internal static void Detached()
    {
        foreach (var v in Visits.Values)
        {
            v.Closed = true;
            if (v.LocalRead is { } pending) pending.Canceled = true;
            v.LocalRead = null;
        }
        Visits.Clear();
        Leaving.Clear();
        _sinceStep = 0;
    }

    // ---- what mods see ----

    /// <summary>The visit of the player entity now (null: none).</summary>
    internal static Visit? VisitOf(EntityId player) => Visits.GetValueOrDefault(player.Value);

    /// <summary>Why the carried values of items held by <paramref name="holder"/> cannot be used yet (null: they can): its
    /// visit's copy is still being decided. A player in game whose visit has not begun counts as one being decided.</summary>
    internal static string? PendingReason(EntityId holder, InstanceStore store)
    {
        if (holder.IsNone) return null;
        if (Visits.TryGetValue(holder.Value, out var v) && Current(v))
            return v.Decided ? null : $"the carried item data of {v} is still being decided (its player's copy is on its way, up to {OfferSteps} seconds): try again";
        if (store.World is not { } world) return null;
        var who = world.Holder(holder);
        if (who.Kind != HolderKind.Player) return null;
        if (who.Character.IsNone || who.Character.IsAccountOnly) return "the inventory has no stable character key";
        return ServerCharacters.Enabled ? null
            : $"the carried item data of character {who.Character.Text} is not decided yet (the player just joined): try again";
    }

    internal static bool Current(Visit v)
    {
        if (v.Closed || v.Epoch != SavesRuntime.Store.Session || VisitOf(v.Entity) != v) return false;
        return v.Stamp != 0 && VisitStamp(v.Entity, v.Key) == v.Stamp;
    }

    private static ulong VisitStamp(EntityId entity, CharacterKey key)
    {
        try
        {
            return SavesRuntime.Store.Instances.World?.Holder(entity) is { Kind: HolderKind.Player } who && who.Character == key
                ? who.Visit : 0;
        }
        catch (KilnUnavailableException) { return 0; }
    }

    // One publisher per capture. A later visit of the same character never inherits a queued delivery.
    internal static Visit? ForCapture(CharacterKey character, CarriedMap? map)
    {
        foreach (var v in Visits.Values.Concat(Leaving))
            if (v.Key == character && v.Decided && v.Epoch == SavesRuntime.Store.Session &&
                SavesRuntime.Store.Carried.HasRoomForCharacter(character, v.MaxCharacters) && CanFinishSave(v))
            {
                LateJoin(v);
                if (map is null || (map.Player == v.Entity.Value && map.JoinId == v.Join?.JoinId)) return v;
            }
        return null;
    }

    /// <summary>The decided visits whose items a save writes now, whether or not it can make a snapshot of them.</summary>
    internal static IEnumerable<Visit> DecidedVisits() => Visits.Values.Concat(Leaving).Where(v => v.Decided && !v.ServerHeld &&
        CanFinishSave(v) && SavesRuntime.Store.Carried.HasRoomForCharacter(v.Key, v.MaxCharacters));

    // ---------------------------------------------------------------------------------------------- client side ----

    // A new hello retires the previous route immediately. Never retain a NetContext across ticks.
    // The same visit's hello again: the world has no offer yet, the answer to the last one may be lost. It is answered
    // again; a file still being read is answered with once, a hello arriving after the world's verdict or an update is
    // ignored, and updates an answer has allowed stay allowed (this hello can have been sent before the offer arrived).
    internal static void ClientHello(CarriedHello m, NetPeer? server)
    {
        var again = m.Character == _clientCharacter && m.Visit == _clientVisit && server == _clientServer;
        if (again && (_reply is not null || _clientDecided)) return;
        DropOffer();
        _clientServer = server;
        _clientCharacter = m.Character;
        _clientVisit = m.Visit;
        if (!again)
        {
            _clientTakesUpdates = false;
            _clientDecided = false;
        }
        _reply = (m, m.Format == Format && m.Imports ? CarriedCompanion.LoadLater(m.Character) : null);
    }

    private static void DropOffer()
    {
        if (_reply?.Read is { } pending) pending.Canceled = true;
        _reply = null;
    }

    internal static void SendOffer(int ownMax, Func<CarriedOffer, bool> send)
    {
        if (_reply is not { } reply) return;
        if (_clientServer is not null && _clientServer != Network.Server)
        {
            DropOffer();
            return;
        }
        var file = reply.Read?.Result;
        if (reply.Read is not null && file is null) return;
        _reply = null;
        var offer = Answer(reply.Hello, ownMax, file);
        if (send(offer) && offer.Withheld is null && _clientCharacter == offer.Character && _clientVisit == offer.Visit)
            _clientTakesUpdates = true;
    }

    private static CarriedOffer Answer(CarriedHello m, int ownMax, CarriedCompanion.Read? file)
    {
        ownMax = Math.Max(0, ownMax);
        if (m.Format != Format) return new CarriedOffer(m.Character, m.Visit, Format, ownMax, null, $"this Kiln reads carried format {Format}, not {m.Format}");
        if (!m.Imports) return new CarriedOffer(m.Character, m.Visit, Format, ownMax, null, "the world takes no carried data");
        var offer = file!.State switch
        {
            CarriedCompanion.State.Ok => new CarriedOffer(m.Character, m.Visit, Format, ownMax, file.Bytes, null),
            CarriedCompanion.State.Unknown => new CarriedOffer(m.Character, m.Visit, Format, ownMax, null, file.Why),
            CarriedCompanion.State.Damaged => new CarriedOffer(m.Character, m.Visit, Format, ownMax, null, "the player's copy is damaged"),
            _ => new CarriedOffer(m.Character, m.Visit, Format, ownMax, null, null),
        };
        var limit = ownMax > 0 && m.MaxBytes > 0 ? Math.Min(ownMax, m.MaxBytes) : Math.Max(ownMax, m.MaxBytes);
        if (offer.Snapshot is not null && limit > 0 && offer.EncodedSize is var size && size > limit)
            return offer with
            {
                Snapshot = null,
                Withheld = $"the copy is {size} bytes as a message, over the {limit}-byte kiln.net message limit between the player and the world " +
                           "(maxMessageBytes in the network settings): it stays with the player",
            };
        return offer;
    }

    /// <summary>The player's side of an update: handed to Kiln.Saves' writer, which decodes and checks it and writes it
    /// through to the player's disk off the tick thread (CarriedCompanion.UpdateLater); acknowledged by
    /// <see cref="ClientAcks"/> once that write landed. False: not this visit's (nothing is written).</summary>
    internal static bool ClientUpdate(CarriedUpdate m)
    {
        if (!_clientTakesUpdates || m.Character != _clientCharacter || m.Visit != _clientVisit) return false;
        _clientDecided = true;
        DropOffer();
        CarriedCompanion.UpdateLater(m.Character, m.Visit, m.Snapshot, m.Id);
        return true;
    }

    /// <summary>The acks of updates whose write landed, for the visit they came for (an update of an earlier visit or
    /// character, one that did not read or was not written, is not acknowledged: the world keeps its own and sends it again
    /// while the visit lasts). Tick thread.</summary>
    internal static IEnumerable<CarriedAck> ClientAcks()
    {
        var told = new HashSet<string>(StringComparer.Ordinal);  // an update that came twice and landed twice: one ack
        foreach (var (character, visit, id, ok, why) in CarriedCompanion.ClientLanded())
        {
            if (!ok)
            {
                SavesRuntime.Log(LogLevel.Warn, $"carried: character {character}'s copy not written ({why}): the world keeps its own");
                continue;
            }
            if (character != _clientCharacter || visit != _clientVisit)
            {
                SavesRuntime.Log(LogLevel.Info, $"carried: character {character}'s copy is snapshot {id[..Math.Min(12, id.Length)]} (written after its visit ended: not acknowledged)");
                continue;
            }
            if (!told.Add(id)) continue;
            SavesRuntime.Log(LogLevel.Info, $"carried: character {character}'s copy is snapshot {id[..Math.Min(12, id.Length)]}");
            yield return new CarriedAck(character, visit, id);
        }
    }

    private static void OnHello(CarriedHello m, NetContext ctx)
    {
        if (!ctx.Sender.IsServer || ctx.Sender != Network.Server || m.Character == Guid.Empty || m.Visit == Guid.Empty) return;
        ClientHello(m, ctx.Sender);
    }

    private static void OnUpdate(CarriedUpdate m, NetContext ctx)
    {
        if (ctx.Sender == _clientServer && ctx.Sender == Network.Server) ClientUpdate(m);
    }

    private static void OnResult(CarriedResult m, NetContext ctx)
    {
        if (ctx.Sender != _clientServer || ctx.Sender != Network.Server || m.Character != _clientCharacter || m.Visit != _clientVisit) return;
        _clientDecided = true;
        DropOffer();  // the world may have timed out while the player's file was being checked
        SavesRuntime.Log(m.Verdict is CarriedVerdict.Accept or CarriedVerdict.Same or CarriedVerdict.Missing ? LogLevel.Info : LogLevel.Warn,
            $"carried: the world's answer for character {m.Character}: {m.Verdict}: {m.Reason}");
    }

    private static void OnOffer(CarriedOffer m, NetContext ctx)
    {
        if (VisitOf(ctx.Sender.Player)?.Link is not PeerLink link || !link.Owns(ctx.Sender)) return;
        Offered(ctx.Sender.Player, m);
    }

    private static void OnAck(CarriedAck m, NetContext ctx)
    {
        if (!Visits.Values.Concat(Leaving).Any(v => v.Token == m.Visit && v.Link is PeerLink link && link.Owns(ctx.Sender))) return;
        Ack(ctx.Sender.Player, m);
    }

    private sealed class PeerLink(NetChannel channel, EntityId player, ulong account, NetPeer? connection) : ICarriedLink
    {
        // Never re-route a queued update to the player now occupying a vacated entity.
        private NetPeer? Peer => connection is { State: NetPeerState.Ready } p && p.Player == player &&
            ((account != 0 && p.AccountId == account) || (p.IsLab && p.StandsIn && p.AccountId == 0)) &&
            Network.PeerOf(player) == p ? p : null;

        public bool Owns(NetPeer sender) => sender == Peer;

        public bool SameConnection(PeerLink other) => connection == other.Connection;
        private NetPeer? Connection => connection;

        public bool Ready => Peer is not null;

        public bool Speaks => Peer is { } p && p.HasChannel(ChannelName);

        public int MaxBytes => channel.MaxMessageBytes;

        public bool Send(CarriedHello m) => Peer is { } p && channel.SendTo(p, m);

        public bool Send(CarriedResult m) => Peer is { } p && channel.SendTo(p, m);

        public bool Send(CarriedUpdate m) => Peer is { } p && channel.SendTo(p, m);
    }
}

/// <summary>One carried value of a player's snapshot (<see cref="Persist.Carried"/>) and the item it is for: one that would
/// go on the item (<see cref="CarriedItemsImportingEvent.Values"/>), or one now on it
/// (<see cref="CarriedItemsImportedEvent.Applied"/>). Since 1.0.0.</summary>
[ServerOnly]
public sealed class CarriedItemValue
{
    internal CarriedItemValue(ItemInstanceRef item, string mod, string key, string json)
    {
        Item = item;
        Mod = mod;
        Key = key;
        Json = json;
    }

    /// <summary>The live item in the player's inventory the value is for.</summary>
    public ItemInstanceRef Item { get; }

    /// <summary>The id of the mod that declared the key.</summary>
    public string Mod { get; }

    /// <summary>The key's name, as that mod declared it (<see cref="Persist.Carried"/>).</summary>
    public string Key { get; }

    /// <summary>The value as JSON, as the player's Kiln offered it (editable there: check it).</summary>
    public string Json { get; }

    /// <summary>Whose value and on what: "&lt;mod's name&gt;: &lt;key&gt; on &lt;item's name&gt;", the mod's id when it has no
    /// name here, and the item by the name players see, never by its id ("Ada's Swords: kills on Rusty Sword"). Never
    /// null or empty.</summary>
    public string DisplayName => $"{NamedCodeInfo.HolderOf(Mod)}: {Key} on {ItemNames.Of(Item.Item).Name}";

    /// <summary>Where the item's name in it comes from.</summary>
    public DisplayNameSource DisplayNameSource => ItemNames.Of(Item.Item).Source;

    /// <summary>The <see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>A player's Kiln offered carried item values (<see cref="Persist.Carried"/>) that this world would take: a first
/// visit, or a descendant of the last snapshot this world made or took. Tick thread, before anything is applied, after
/// Kiln's own checks (the character, the visit, the record of each value's place, the live item now). Cancel keeps the
/// whole offer for inspection on this world and leaves the player's copy alone. Not raised when imports are off
/// (<c>importProgress</c>). Since 1.0.0.</summary>
[ServerOnly]
public sealed class CarriedItemsImportingEvent : CancelableEvent
{
    internal CarriedItemsImportingEvent(CharacterKey character, EntityId player, string displayName, DisplayNameSource source, ulong revision,
        ulong worldRevision, List<CarriedItemValue> values)
    {
        Character = character;
        Player = player;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Carried item data" : displayName;
        DisplayNameSource = source;
        Revision = revision;
        WorldRevision = worldRevision;
        Values = values.AsReadOnly();
    }

    /// <summary>"Carried item data of" the player's name (or the character's id). Never null or empty.</summary>
    public string DisplayName { get; }

    /// <summary><see cref="DisplayNameSource.Game"/> for the player's name, <see cref="DisplayNameSource.Derived"/> otherwise.</summary>
    public DisplayNameSource DisplayNameSource { get; }

    /// <summary>The character whose carried values these are: the one the player is in game as.</summary>
    public CharacterKey Character { get; }

    /// <summary>The player's entity in game: the values go onto items in its inventory.</summary>
    public EntityId Player { get; }

    /// <summary>The offered snapshot's revision.</summary>
    public ulong Revision { get; }

    /// <summary>The revision of the last snapshot of this character's carried values that this world made or took (0: none, a
    /// first visit).</summary>
    public ulong WorldRevision { get; }

    /// <summary>The values that would go on items now. Values of items that changed, of look-alikes or of places the join
    /// did not rebuild are not here: they are kept on this world, not attached.</summary>
    public IReadOnlyList<CarriedItemValue> Values { get; }

    /// <summary>Shown in the log and sent to the player's Kiln when canceled.</summary>
    public string Reason { get; set; } = "canceled by a handler";
}

/// <summary>A player's carried item values (<see cref="Persist.Carried"/>) are on their items here: the snapshot is this
/// world's last, and the next save descends from it. Tick thread. Not cancelable. Since 1.0.0.</summary>
[ServerOnly]
public sealed class CarriedItemsImportedEvent : KilnEvent
{
    internal CarriedItemsImportedEvent(CharacterKey character, EntityId player, string displayName, DisplayNameSource source, ulong revision,
        List<CarriedItemValue> applied, int kept)
    {
        Character = character;
        Player = player;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Carried item data" : displayName;
        DisplayNameSource = source;
        Revision = revision;
        Applied = applied.AsReadOnly();
        Kept = kept;
    }

    /// <summary>"Carried item data of" the player's name (or the character's id). Never null or empty.</summary>
    public string DisplayName { get; }

    /// <summary><see cref="DisplayNameSource.Game"/> for the player's name, <see cref="DisplayNameSource.Derived"/> otherwise.</summary>
    public DisplayNameSource DisplayNameSource { get; }

    /// <summary>The character whose carried values these are: the one the player is in game as.</summary>
    public CharacterKey Character { get; }

    /// <summary>The player's entity in game: the values are on items in its inventory.</summary>
    public EntityId Player { get; }

    /// <summary>The snapshot's revision.</summary>
    public ulong Revision { get; }

    /// <summary>The values now on items.</summary>
    public IReadOnlyList<CarriedItemValue> Applied { get; }

    /// <summary>How many values of the snapshot were not attached: this world keeps them for inspection
    /// (<see cref="CarriedItemStatus.ParkedCount"/> counts the kept offers, not their values).</summary>
    public int Kept { get; }
}
