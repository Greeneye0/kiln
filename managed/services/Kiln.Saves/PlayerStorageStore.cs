// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>The save bridge's narrow internal face. The engine must return the frozen records and witness of the SAME
/// character capture, never a later live inventory read. Until that capture is ready Freeze returns null.</summary>
internal interface IPlayerStoragePersistence
{
    StorageFreeze? Freeze(CharacterKey character, EntityId player, uint generation);
    void ClearWorld() { }
    bool AutomaticRegistration => false;
    /// <summary>This persistence stages the save once more after the game's character captures (kiln.items.storage's
    /// captures-done stage), the save's last staging (saves-io: the earlier stagings of that save wait for it).</summary>
    bool StagesAtCapturesDone => false;
    string? WitnessOf(EntityId player);
    /// <summary>The character in game on this entity now (null: none, or not known).</summary>
    CharacterKey? CharacterOf(EntityId player) => null;
    bool ExtraMainPages(EntityId player) => false;
    IReadOnlyDictionary<string, int> Registrations { get; }
    void Restore(EntityId player, JsonObject storages, bool paired, string source, long revision);
    void Park(EntityId player, JsonObject parked);
    void Lock(EntityId player) { }
    IReadOnlyDictionary<string, EntityId> Holders(EntityId player) => new Dictionary<string, EntityId>();
    IReadOnlyList<StorageInstanceHolder> InstanceHolders(EntityId player) => Holders(player).Select(h => new StorageInstanceHolder(h.Key, h.Value)).ToArray();
    /// <summary>Why kiln.items gives no carried pairs at all now (Persist.Carried, since 1.0.0); null: it gives them.</summary>
    string? CarriedPairsOff => "this item source gives no carried pairs";
    /// <summary>The carried pairs of <paramref name="player"/>'s current join (Persist.Carried, since 1.0.0), or null with
    /// <paramref name="why"/>.</summary>
    CarriedMap? CarriedJoin(EntityId player, out string why)
    {
        why = CarriedPairsOff ?? "no carried pairs";
        return null;
    }
}

/// <summary>A storage restore that cannot run in this service step (the writer is busy): try again at the next one.</summary>
internal sealed class StorageRestoreDeferredException(string message) : InvalidOperationException(message);

internal readonly record struct StorageInstanceHolder(string Key, EntityId Holder, bool Temporary = false);
internal sealed record StorageFreeze(string Witness, JsonObject Storages, JsonObject? Parked = null, JsonArray? Quarantine = null);

/// <summary>One world's server copies and pending carried updates. Pending generations remain on a failed world write;
/// only a matching world-written event publishes the carried copy.</summary>
internal sealed class PlayerStorageStore(WorldStore owner)
{
    internal const string Prefix = "player-storage/", Mod = "kiln-items", Key = "storage";
    internal static string Scope(CharacterKey key) =>
        ServerCharacters.Enabled ? "server-player-storage/" + ServerCharacters.DataKey(key).Text : Prefix + key.Text;
    // Account mode has one storage document regardless of the local character that the account selected.
    // The containing bundle binds the account and only server-owned data can use its account-only document.
    private static Guid DocumentId(CharacterKey key) => ServerCharacters.DataKey(key).Id;
    internal IPlayerStoragePersistence? Native;
    private readonly Dictionary<CharacterKey, Visit> _visits = [];
    private readonly Dictionary<uint, Dictionary<CharacterKey, string>> _pending = [];
    private readonly Dictionary<CharacterKey, string> _committed = [];
    private readonly Dictionary<CharacterKey, string?> _committedServer = [];
    private readonly Dictionary<uint, Dictionary<CharacterKey, string>> _pendingServer = [];
    private readonly Dictionary<uint, (EntityId Player, int Offset)> _instanceOwners = [];
    private readonly HashSet<uint> _ordinaryHolders = [];
    private readonly Dictionary<uint, SaveWriter.StageJob> _stages = [];
    private readonly Dictionary<uint, string> _carriedBlocked = [];
    private readonly System.Collections.Concurrent.ConcurrentQueue<(uint Generation, bool Success, SaveWriter.StageJob Job)> _outcomes = new();
    /// <summary>World writes that went ahead of their staging (<see cref="Committed"/>), with the staging each waited for.</summary>
    private readonly Dictionary<uint, SaveWriter.StageJob> _ahead = [];
    /// <summary>Generations whose newest staging could not be written (its tries failed): a world write of one is a failure.</summary>
    private readonly HashSet<uint> _unwritten = [];
    /// <summary>World writes that completed before their staging was on disk (since 0.2.0-dev.31.5): a delay, not a failure,
    /// as long as the writer catches up (DurabilityLag). Tests give it their own clock.</summary>
    internal DurabilityLag Lag { get; set; } = new(DurabilityLag.SystemClock);
    internal string? Failure { get; private set; }
    internal void Failed(string reason)
    {
        Failure = reason;
        SavesRuntime.Log(LogLevel.Error, "player-storage: persistence degraded: " + reason + "; pairs kept in memory, next save retries");
        SaveFailures.Failed();
        ReportCapability();
    }
    internal void ReportCapability()
    {
        try
        {
            Capabilities.Report("saves.player_storage", Failure is null ? Native is null ? CapabilityState.Unavailable : CapabilityState.Available : CapabilityState.Unavailable,
                Failure is not null ? CapabilityReason.Faulted : Native is null ? CapabilityReason.ServiceMissing : CapabilityReason.None,
                Failure ?? (Native is null ? "items.storage.persist is unavailable" : ""));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            SavesRuntime.Log(LogLevel.Warn, "player-storage: capability report refused: " + e.Message);
        }
    }
    internal void Track(SaveWriter.StageJob job)
    {
        if (!_pending.ContainsKey(job.Gen)) return;
        _stages[job.Gen] = job;
        _unwritten.Remove(job.Gen);  // an earlier staging of it that failed is not the one its world write waits for now
        job.Finished = success => _outcomes.Enqueue((job.Gen, success, job));
        foreach (var older in _stages.Keys.OrderByDescending(x => x).Skip(2).ToArray()) _stages.Remove(older);
    }
    internal void PollWrites()
    {
        while (_outcomes.TryDequeue(out var result))
        {
            Say(Lag.Landed(result.Generation, result.Success, result.Job));
            if (result.Success)
            {
                if (_ahead.TryGetValue(result.Generation, out var waited) && ReferenceEquals(waited, result.Job))
                {
                    _ahead.Remove(result.Generation);
                    SendToLeavers(result.Generation);
                }
                continue;
            }
            // the generation's world write is a failure when the staging that failed is the one it waits for (the newest)
            if (!_stages.TryGetValue(result.Generation, out var newest) || ReferenceEquals(newest, result.Job))
            {
                _unwritten.Add(result.Generation);
                while (_unwritten.Count > 16) _unwritten.Remove(_unwritten.Min());
            }
            Failed($"pending generation {result.Generation} could not be written");
        }
        foreach (var (generation, age) in Lag.Stuck())
            Failed($"world generation {generation} was written {age.TotalSeconds:F0} s ago and Kiln.Saves' writer has still not put its storage on disk");
        Say(Lag.Summary());
    }

    /// <summary>The pairs of a generation whose world write went ahead of its staging are on disk now, and their world
    /// save is written. A player still here gets theirs with the next save; one who left is in no later save.</summary>
    private void SendToLeavers(uint generation)
    {
        if (!_pending.TryGetValue(generation, out var pending)) return;
        foreach (var (character, json) in pending.ToArray())
        {
            // (staged in a visit before this one: not this visit's to send)
            if (_visits.GetValueOrDefault(character) is not { First: > 0 } visit || generation < visit.First) continue;
            if (!CharacterSync.HasLeft(character))
            {
                _landed[character] = json;  // the player may be gone already, seen only at the next check: PublishLanded
                continue;
            }
            if (_pendingServer.GetValueOrDefault(generation)?.Remove(character, out var server) == true) _committedServer[character] = server;
            pending.Remove(character);
            _committed[character] = json;
            CharacterSync.SendLeft(character);
        }
    }

    /// <summary>Pairs on disk with their world save, of characters that still counted as here then.</summary>
    private readonly Dictionary<CharacterKey, string> _landed = [];

    /// <summary>A visit ends: a pair of it that landed since the last save goes with it, no later save has this character.</summary>
    internal void PublishLanded(CharacterKey character)
    {
        PollWrites();
        if (_landed.Remove(character, out var json)) _committed[character] = json;
    }

    private static void Say((LogLevel Level, string Text)? line)
    {
        if (line is var (level, text)) SavesRuntime.Log(level, text);
    }
    private sealed class Visit(EntityId player, PlayerStorageDocument document)
    {
        internal readonly EntityId Player = player;
        internal PlayerStorageDocument Document = document;
        internal bool Restored, Withheld, Local;
        internal uint First;  // the first generation staged in this visit (0: none yet)
        /// <summary>What the join restored, and the highest number this server had then: what a late copy is judged by.</summary>
        internal List<string> Arrived = [];
        internal long ArrivedRevision;
        /// <summary>Held stacks that are not in the player's copy, since they do not fit (<see cref="PlayerStorageDocument.WriteCarried"/>).</summary>
        internal int Left;
        /// <summary>The player's own copy, offered in time, stays as they brought it (<see cref="StaysApart"/>).</summary>
        internal bool Apart;
        internal JsonArray? LastQuarantine;
        internal string HeldReason = PlayerStorageDocument.StaleReason;
        internal CharacterKey Character;
        internal Dictionary<string, int> Bands = new(StringComparer.Ordinal);
        internal string Registration = "";
        internal string? Notice;
        internal string? Name;
        /// <summary>How an admin names this player in /playerstorage: never the entity id, which the next player in the
        /// slot gets. The name (quoted when it has spaces or quotes), else the character id.</summary>
        internal string Token => Name is { Length: > 0 } n
            ? n.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '\\') ? "\"" + n.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : n
            : Character.Id.ToString();
    }

    internal void Clear()
    {
        _resetScopes.Clear(); _visits.Clear(); _pending.Clear(); _committed.Clear(); _committedServer.Clear(); _pendingServer.Clear(); _stages.Clear(); _carriedBlocked.Clear();
        _instanceOwners.Clear(); _ordinaryHolders.Clear(); _landed.Clear();
        while (_outcomes.TryDequeue(out _)) { }
        _unwritten.Clear();
        _ahead.Clear();
        Say(Lag.Summary(force: true));  // the world closes: what was counted of its delays, as kiln.saves does at its stop
        Lag.Clear();
        Native?.ClearWorld();
        if (Failure is not null)
        {
            Failure = null;
            ReportCapability();
        }
    }
    internal string? Carried(CharacterKey character) => _committed.GetValueOrDefault(character);

    /// <summary>The /playerstorage listing of the character a player joined with, or null when this world has none.</summary>
    internal IReadOnlyList<string>? Listing(EntityId player)
    {
        if (_visits.FirstOrDefault(v => v.Value.Player == player) is not { Value: { } visit, Key: var character }) return null;
        var lines = new List<string>();
        if (visit.Document.ReadOnly)
        {
            lines.Add($"player {visit.Name ?? "(name unknown)"}, character {character}: storage saved by a newer Kiln, kept whole and read-only here");
            return lines;
        }
        var current = visit.Document.Data["current"]!;
        lines.Add($"player {visit.Name ?? "(name unknown)"}, character {character}: revision {visit.Document.Revision}{(visit.Withheld ? $", held: {visit.HeldReason}" : "")}");
        foreach (var (key, bag) in current["storages"]!.AsObject())
            lines.Add($"  {key}: {bag?["records"]?.AsArray().Count ?? 0} stack(s) in storage");
        foreach (var (key, bag) in current["parked"]!.AsObject())
        {
            var reason = bag?["parkReason"]?.GetValue<string>() ?? PlayerStorageDocument.ParkReason(bag!.AsObject()) switch
            {
                2 => "more items than slots", 3 => "the storage's filter refuses them", _ => "storage or item not registered",
            };
            if (bag?["parkReason"] is not null && bag["records"]!.AsArray().Count(r => r?["waits"] is not null) is > 0 and var waits) reason += $"; {waits} of them only wait for their mod";
            lines.Add($"  {key}: {bag?["records"]?.AsArray().Count ?? 0} stack(s) parked ({reason}); release: /{PlayerStorageCommand.Name} release {visit.Token} {key}");
        }
        if (visit.Document.Data["quarantine"]!.AsArray().Count is var quarantined and > 0)
            lines.Add($"  {quarantined} quarantined record(s): bytes kept, not releasable by this command");
        return lines;
    }

    /// <summary>A player of this world's storage visits by name (the /playerstorage token) or character id. One account's
    /// characters share its platform name, and a visit stays after its character left: the visit whose character is in
    /// game on its entity now wins, else the first match.</summary>
    internal EntityId? FindPlayer(string text)
    {
        EntityId? first = null;
        foreach (var (character, visit) in _visits)
            if ((visit.Name is { Length: > 0 } n && string.Equals(n, text, StringComparison.OrdinalIgnoreCase))
                || (Guid.TryParse(text, out var id) && id == character.Id))
            {
                if (Native?.CharacterOf(visit.Player) == character) return visit.Player;
                first ??= visit.Player;
            }
        return first;
    }

    /// <summary>Whether the player's storage visit is still the character in game on that entity (entity ids are reused by
    /// the next player in the slot).</summary>
    internal bool InGameAs(EntityId player)
    {
        if (Native is null || _visits.FirstOrDefault(v => v.Value.Player == player) is not { Value: not null, Key: var character }) return false;
        return Native.CharacterOf(player) is { } now ? now == character : Native.WitnessOf(player) is not null;
    }

    /// <summary>Whether the character a player joined with has records parked under the key (a hold included).</summary>
    internal bool IsParked(EntityId player, string key) =>
        _visits.Values.FirstOrDefault(v => v.Player == player) is { Document.ReadOnly: false } visit
        && visit.Document.Data["current"]?["parked"]?[key]?["records"] is System.Text.Json.Nodes.JsonArray { Count: > 0 };
    internal string? Notice(CharacterKey character) => _visits.GetValueOrDefault(character)?.Notice;

    // An old pending save or an in-memory leave witness must not repopulate an inventory we just reset.
    private readonly HashSet<string> _resetScopes = [];

    internal void ResetServerCharacter(CharacterKey key)
    {
        if (!ServerCharacters.Enabled) return;
        var scope = Scope(key);
        _resetScopes.Add(scope);
        owner.FindBundle(scope)?.Keys.Clear();
        foreach (var old in _visits.Keys.Where(k => Scope(k) == scope).ToArray()) _visits.Remove(old);
        foreach (var old in _committed.Keys.Where(k => Scope(k) == scope).ToArray()) _committed.Remove(old);
        foreach (var old in _committedServer.Keys.Where(k => Scope(k) == scope).ToArray()) _committedServer.Remove(old);
        foreach (var old in _landed.Keys.Where(k => Scope(k) == scope).ToArray()) _landed.Remove(old);
        foreach (var map in _pending.Values.Concat(_pendingServer.Values))
            foreach (var old in map.Keys.Where(k => Scope(k) == scope).ToArray()) map.Remove(old);
    }

    private static PlayerStorageDocument ReadServer(string json, CharacterKey character) =>
        PlayerStorageDocument.Read(json, DocumentId(character), PlayerStorageDocument.ServerMaxBytes, personal: !ServerCharacters.Enabled);

    internal PlayerStorageDocument? Read(CharacterKey character)
    {
        var json = owner.FindBundle(Scope(character))?.Keys.GetValueOrDefault(Key)?.Json;
        if (json is null) return null;
        try { return ReadServer(json, character); }
        catch (InvalidDataException e)
        {
            SavesRuntime.Log(LogLevel.Warn, $"player-storage: server copy for {character} is unusable and kept: {e.Message}");
            // Preserve the whole unparseable value rather than replacing it with an empty document.
            return new PlayerStorageDocument(new JsonObject(), true, json);
        }
    }

    /// <summary>Whether the player's copy <paramref name="offered"/> shows the storage this world sent it last: that pair is
    /// in it, in use or kept, or (after many saves elsewhere) its note of what this world put into it last says so.</summary>
    /// <param name="same">It does not show it, and holds the same items as this world all the same.</param>
    internal bool Shows(CharacterKey character, string? offered, out bool same)
    {
        same = false;
        try
        {
            var pair = CharacterStore.StorageSentOf(character);
            var theirs = offered is null ? null : PlayerStorageDocument.Read(offered, character.Id);
            if (theirs?.NumberOf(pair) is not null) return true;
            if (theirs is { ReadOnly: true } || Read(character) is not { ReadOnly: false } mine) return false;
            if (mine.NumberOf(pair) is { } number && theirs?.Seen(SavesRuntime.WorldId)?.Revision >= number) return true;
            same = PlayerStorageDocument.HeldId(mine.Data["current"]!.AsObject())
                == (theirs is null ? PlayerStorageDocument.NoItems : PlayerStorageDocument.HeldId(theirs.Data["current"]!.AsObject()));
            return false;
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or FormatException or OverflowException
            or System.Text.Json.JsonException or ArgumentException)
        {
            return false;  // a damaged copy shows nothing; the join says so, and their progress is still decided about
        }
    }

    /// <summary>The character came back: nothing of the visit before is sent any more, not even before this one's join.</summary>
    internal void NewVisit(CharacterKey character)
    {
        _committed.Remove(character);
        _landed.Remove(character);
    }

    /// <summary>What the player is told when their own copy stays as they brought it.</summary>
    internal const string ApartNotice = "The extra storage you brought is not loaded here: this server has its own for you. Yours is kept as it was. " +
        "To use yours here, first put what you need from this one into your backpack, then play in a world of your own for a bit and join again.";

    /// <summary>Whether this server's storage goes to the player's copy in this visit (true: it does not, their copy stays as
    /// they brought it). Never over a late copy that holds what this server has not had
    /// (<see cref="PlayerStorageDocument.Covers"/>). Over one offered in time, whose join chose this server's pair, it does as
    /// ever (it can be an old copy of this server's, or of a character save that was rolled back), except when that copy is
    /// surely from elsewhere: made in a hosted world and never through a server (<see cref="PlayerStorageDocument.FromHome"/>),
    /// or left with the player before (<see cref="CharacterStore.KeptOf"/>).</summary>
    private static bool StaysApart(CharacterKey character, Visit visit, PlayerStorageDocument theirs, bool late)
    {
        // (what this server sent last is its own, also when its pairs no longer show it: a visit of many saves without an offer)
        var covered = theirs.CurrentPairId == CharacterStore.StorageSentOf(character) || visit.Document.Covers(theirs, visit.Arrived);
        // (what they hold is here too: this storage goes on for theirs, with what their copy says about other worlds)
        if (covered) visit.Document.MergeSeen(theirs);
        var kept = CharacterStore.KeptOf(character);
        var known = kept > 0 && theirs.Revision >= kept;
        // (every copy sent from here has a number this server had reached before the join)
        var elsewhere = known || (!visit.Local && theirs.FromHome) || (late && theirs.Revision > visit.ArrivedRevision);
        CharacterStore.SetKept(character, covered || !elsewhere ? 0 : known ? kept : Math.Max(1, theirs.Revision));
        return !covered && (late || elsewhere);
    }

    /// <summary>An update of the character's storage is in their copy.</summary>
    internal void Arrived(CharacterKey character, string? storage)
    {
        if (storage is not null) _visits.GetValueOrDefault(character)?.Document.Arrived(storage);
    }

    /// <summary>Whether the last join left the player's own copy with them.</summary>
    internal bool Apart(CharacterKey character) => _visits.GetValueOrDefault(character)?.Apart == true;

    internal StorageChoice? Join(CharacterKey character, EntityId player, string witness, string? clientJson, bool trustClient, bool local = false,
        string? name = null)
    {
        owner.EnsureOpen();
        if (character.IsNone || character.IsAccountOnly) return null;
        // The world's records are not read yet. A null answer would end this session's restore for good.
        if (owner.LoadDeferred) throw new StorageRestoreDeferredException("the world's mod data is not read yet; player storage restore deferred");
        NewVisit(character); // A travelling offer must never be overwritten by this world's old carried update.
        if (ServerCharacters.Enabled)
        {
            clientJson = null;
            trustClient = false;
            // An account may have rejoined with both a different entity and a different local character.
            foreach (var old in _visits.Keys.Where(k => k != character && Scope(k) == Scope(character)).ToArray()) _visits.Remove(old);
        }
        var servers = new List<PlayerStorageDocument>();
        if (Read(character) is { } stored) servers.Add(stored);
        if (_committedServer.TryGetValue(character, out var durable) && durable is not null)
            servers.Add(ReadServer(durable, character));
        foreach (var json in _resetScopes.Contains(Scope(character)) ? [] : owner.PendingStorageValues(Scope(character)))
        {
            try { servers.Add(ReadServer(json, character)); }
            catch (InvalidDataException e) { SavesRuntime.Log(LogLevel.Warn, $"player-storage: pending copy for {character} unusable: {e.Message}"); }
        }
        var server = servers.FirstOrDefault(d => d.ReadOnly) ?? servers
            .Select(d => (Document: d, Choice: PlayerStorageDocument.Choose(witness, d, null)))
            .OrderByDescending(x => x.Choice?.Paired ?? false).ThenByDescending(x => x.Choice?.Revision ?? -1).FirstOrDefault().Document;
        PlayerStorageDocument? client = null;
        if (clientJson is not null)
        {
            try { client = PlayerStorageDocument.Read(clientJson, character.Id); }
            catch (InvalidDataException e) { SavesRuntime.Log(LogLevel.Warn, $"player-storage: client copy for {character} refused and kept by client: {e.Message}"); }
        }
        if (server?.ReadOnly == true || client?.ReadOnly == true)
        {
            _visits[character] = new Visit(player, client?.ReadOnly == true ? client : server!);
            _committed.Remove(character);
            Native?.Lock(player);
            SavesRuntime.Log(LogLevel.Warn, $"player-storage: {character}: unsupported document parked whole, storage read-only");
            return null;
        }
        var choice = PlayerStorageDocument.Choose(witness, server, client, trustClient);
        var selected = choice?.Source == "client" ? client : server;
        var document = selected is null ? PlayerStorageDocument.Empty(DocumentId(character))
            : ReadServer(selected.Write(32, PlayerStorageDocument.ServerMaxBytes), character);
        if (choice is not null)
        {
            var previous = (JsonObject)document.Data["current"]!.DeepClone();
            var promoted = (JsonObject)choice.Pair.DeepClone();
            promoted.Remove("revision");
            promoted.Remove(PlayerStorageDocument.OfferedMark);  // taken now: this document's own line goes on from it
            if (JsonNode.DeepEquals(previous["emptyFallback"], promoted["emptyFallback"])
                && JsonNode.DeepEquals(previous["storages"], promoted["storages"]) && JsonNode.DeepEquals(previous["parked"], promoted["parked"]))
            {
                // Share the payload without discarding recovery information: an older character may need any alias.
                var selectedWitness = promoted["witness"]!.GetValue<string>();
                var aliases = new JsonArray();
                foreach (var pair in PlayerStorageDocument.Pairs(previous, document.Revision).Concat(PlayerStorageDocument.Pairs(choice.Pair, choice.Revision))
                    .Where(p => p.Witness != selectedWitness).GroupBy(p => p.Witness).Select(g => g.OrderByDescending(p => p.Revision).First()))
                    aliases.Add(new JsonObject { ["witness"] = pair.Witness, ["revision"] = pair.Revision, ["worldRev"] = pair.WorldRev });
                if (aliases.Count > 0) promoted["pairs"] = aliases;
                else promoted.Remove("pairs");
            }
            else
            {
                // The chosen historical payload differs: keep the old current and the chosen copy's history.
                previous["revision"] = document.Revision;
                document.Data["history"]!.AsArray().Insert(0, previous);
                promoted.Remove("pairs");
            }
            document.Data["current"] = promoted;
            document.Data["revision"] = Math.Max(servers.Select(d => d.Revision).DefaultIfEmpty(0).Max(), trustClient ? client?.Revision ?? 0 : 0);
            SavesRuntime.Log(choice.Paired ? LogLevel.Info : LogLevel.Warn,
                $"player-storage: {character}: {(choice.Paired ? "paired" : "unpaired: newest revision; character changed outside Kiln")}, {choice.Source}, revision {choice.Revision}");
        }
        foreach (var copy in servers) document.MergeReturns(copy);
        document.MergeReturns(client); // Evidence can withhold an untrusted copy, never add its item records or counter.
        // The player's copy counts from here on. What only this server had is not lost with that: an admin can give it back.
        var held = new List<(string Key, int Stacks)>();
        var (known, lost, had) = (true, 0, 0);
        if (choice?.Source == "client")
        {
            document.Share(document.Revision, PlayerStorageDocument.HeldId(document.Data["current"]!.AsObject()));
            if (servers.MaxBy(d => d.Revision) is { } replaced)
            {
                var only = replaced.OnlyHere(client!, SavesRuntime.WorldId, CharacterStore.KeptOf(character) > 0, out known);
                if (only.Count != 0) held = document.Hold(only, player.Value);
                lost = only.Sum(b => b.Bag["records"]!.AsArray().Count) - held.Sum(h => h.Stacks);
                had = replaced.Held().Count - held.Sum(h => h.Stacks) - lost;
                document.MergeQuarantine(replaced);
            }
        }
        else if (server is null) document.Share(0, PlayerStorageDocument.NoItems);
        else if (!server.KeepsShared) document.ShareWith(trustClient ? client : null);
        foreach (var old in _visits.Where(v => v.Key != character && v.Value.Player == player).Select(v => v.Key).ToArray()) _visits.Remove(old);
        var visit = _visits[character] = new Visit(player, document) { Local = local, Character = character, Name = name,
            Notice = choice is { Paired: false } ? "Storage restored without a matching character save (newest revision). See kiln.log for the source." : null,
            Arrived = document.Held(), ArrivedRevision = document.Revision };
        if (client is not null && trustClient && choice?.Source != "client" && StaysApart(character, visit, client, late: false))
            (visit.Apart, visit.Notice) = (true, ApartNotice);
        var returned = choice is { Paired: false, Source: "server" }
            && ((client is not null && client.LatestReturnRevision > 0 && !client.AcknowledgesAfterReturn(choice))
                || (client is null && Native?.ExtraMainPages(player) == true));
        if (returned)
        {
            visit.Withheld = true;
            visit.HeldReason = "returned outside Kiln";
        }
        else if (!trustClient && choice is { Paired: false } && client is { ReadOnly: false } && client.Revision > choice.Revision)
            visit.Withheld = true;
        if (visit.Withheld)
            visit.Notice = $"Your stored items on this server are held because your character changed outside Kiln. An admin can review /playerstorage list {visit.Token} and release them with /playerstorage release {visit.Token} <key>.";
        Restore(visit, choice?.Paired ?? true, choice?.Source ?? "new");
        if (visit.Apart)
            SavesRuntime.Log(LogLevel.Warn, $"player-storage: {character}: the player's own copy (revision {client!.Revision}) was not chosen and holds storage this server has not had; the player keeps it and gets no storage from here this visit");
        if (choice?.Source == "client")
        {
            string Copies() => $"the player's own copy (revision {client!.Revision}) replaces this server's (revision {servers.Max(d => d.Revision)})";
            if (held.Count + lost != 0) visit.Notice = "The extra storage you brought is used here now.";
            if (held.Count != 0)
            {
                SavesRuntime.Log(LogLevel.Warn, $"player-storage: {character}: {Copies()}, and the two went separate ways: what only this server had is held for an admin. Before a release, look at what the player carries: after a crash the same items can be there too");
                var (who, back) = local ? ("you", "take it back") : ("an admin", "give it back");
                visit.Notice += $" What only this server had for you ({held.Sum(h => h.Stacks)} stack(s)) is held: {who} can look at it with /playerstorage list {visit.Token} and {back} with /playerstorage release {visit.Token} {(held.Count == 1 ? held[0].Key : "<key>")}.";
                foreach (var (key, stacks) in held)
                    SavesRuntime.Log(LogLevel.Warn, $"player-storage: player {name ?? "(name unknown)"}, character {character}, key {key}: {stacks} stacks held ({PlayerStorageDocument.StaleReason}); admin release: /playerstorage release {visit.Token} {key}");
            }
            if (lost != 0)
            {
                visit.Notice += $" {lost} stack(s) only this server had for you have no room beside it. They are kept in this server's data, and no command gives them back.";
                SavesRuntime.Log(LogLevel.Warn, $"player-storage: {character}: {Copies()}. {lost} stack(s) only this server had have no room beside it ({PlayerStorageDocument.MaxStorages} storages): their bytes are in quarantine, and no command gives them back");
            }
            if (!known && had > 0)
                SavesRuntime.Log(LogLevel.Warn, $"player-storage: {character}: {Copies()}. Whether it ever had {had} stack(s) of this server's is not known, and they are not held: an older Kiln saved this server's, the world was put back to an older save, or they came here with another copy of the player's than this one. Older saves of this world have them");
            CharacterStore.SetKept(character, 0);
        }
        if (visit.Withheld)
            foreach (var (key, bag) in visit.Document.Data["current"]!["parked"]!.AsObject())
                SavesRuntime.Log(LogLevel.Warn, $"player-storage: player {name ?? "(name unknown)"}, character {character}, key {key}: {bag!["records"]!.AsArray().Count} stacks held ({bag["parkReason"]}); admin release: /playerstorage release {visit.Token} {key}");
        return choice;
    }

    /// <summary>A trusted player's copy that came after the join decided without it: never swapped in. Where this server's
    /// updates may replace it (true), its pairs ride on as the oldest history. Otherwise the player's own storage stays with
    /// them and out of this document: the next save's number goes above every pair in it, and this server's copy would beat
    /// theirs at a later join that both match.</summary>
    internal bool KeepLate(CharacterKey character, string clientJson)
    {
        if (!_visits.TryGetValue(character, out var visit) || visit.Document.ReadOnly) return false;
        PlayerStorageDocument late;
        try { late = PlayerStorageDocument.Read(clientJson, character.Id); }
        catch (InvalidDataException e)
        {
            SavesRuntime.Log(LogLevel.Warn, $"player-storage: {character}: late client copy unusable, the player keeps it: {e.Message}");
            return false;
        }
        if (late.ReadOnly)
        {
            SavesRuntime.Log(LogLevel.Warn, $"player-storage: {character}: late client copy was saved by a newer Kiln, the player keeps it");
            return false;
        }
        if (StaysApart(character, visit, late, late: true))
        {
            visit.Document.MergeReturns(late);
            if (!visit.Withheld) visit.Notice = ApartNotice;
            SavesRuntime.Log(LogLevel.Warn, $"player-storage: {character}: client copy (revision {late.Revision}) came after the join was decided; not restored; it holds storage this server has not had, so the player keeps it and gets no storage from here this visit");
            return false;
        }
        var added = visit.Document.KeepAsHistory(late);
        SavesRuntime.Log(LogLevel.Warn, $"player-storage: {character}: client copy came after the join was decided; not restored, {added} pair(s) kept as history");
        return true;
    }

    private void Restore(Visit visit, bool paired, string source)
    {
        if (Native is null || visit.Document.ReadOnly) return;
        var current = visit.Document.Data["current"]!.AsObject();
        EnsureBands(visit);
        var (active, parked) = PlayerStorageDocument.Partition(current["storages"]!.AsObject(), current["parked"]!.AsObject(),
            visit.Withheld ? new Dictionary<string, int>() : Native.Registrations, visit.Document.Data["quarantine"]!.AsArray(), visit.Player.Value);
        if (visit.Withheld)
            foreach (var bag in parked.Select(x => x.Value).OfType<JsonObject>())
            {
                foreach (var record in bag["records"]!.AsArray().OfType<JsonObject>()) record.Remove("waits");  // all of it is held now
                if (PlayerStorageDocument.ParkReason(bag) <= (visit.HeldReason == "returned outside Kiln" ? 19 : 17))
                {
                    bag["parkReason"] = visit.HeldReason;
                    bag["nativeParkReason"] = visit.HeldReason == "returned outside Kiln" ? 19 : 17;
                }
            }
        Native.Restore(visit.Player, active, paired, source, visit.Document.Revision);
        Native.Park(visit.Player, parked);
        current["storages"] = active;
        current["parked"] = parked;
        visit.Restored = true;
        visit.Registration = string.Join(";", Native.Registrations.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value}"));
    }

    internal void Stage(uint generation)
    {
        if (Native is null || owner.LoadDeferred) return;
        _carriedBlocked.Remove(generation);
        foreach (var (character, visit) in _visits)
        {
            if (visit.Document.ReadOnly) continue;
            try { StageVisit(generation, character, visit); }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException or FormatException or OverflowException
                or System.Text.Json.JsonException or ArgumentException or KeyNotFoundException)
            {
                // One character's storage must never stop the world's mod data from being staged. Its previous server
                // and carried copies stay as they were; the next save tries again, and this save's commit says so.
                _carriedBlocked[generation] = $"character {character}: storage not staged with generation {generation}: {e.Message}";
                Failed(_carriedBlocked[generation]);
            }
        }
    }

    private void StageVisit(uint generation, CharacterKey character, Visit visit)
    {
        var native = Native!;
        var registration = string.Join(";", native.Registrations.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value}"));
        if (!visit.Restored || (!native.AutomaticRegistration && visit.Registration != registration)) Restore(visit, true, "registration");
        if (native.Freeze(character, visit.Player, generation) is not { } frozen) return;
        var current = visit.Document.Data["current"]!.AsObject();
        var next = ReadServer(visit.Document.Write(32, PlayerStorageDocument.ServerMaxBytes), character);
        var frozenStorages = (JsonObject)frozen.Storages.DeepClone();
        var frozenParked = frozen.Parked is null ? current["parked"]!.AsObject() : PreserveParked(current["parked"]!.AsObject(), frozen.Parked);
        var emptyFallback = !ServerCharacters.Enabled
            && (PlayerStorageDocument.IsEmptyFallback(current) || AllRejected(current, frozen.Quarantine, visit.LastQuarantine))
            && PlayerStorageDocument.EmptyBags(frozenStorages, frozenParked);
        next.Capture(frozen.Witness, generation, frozenStorages, frozenParked, emptyFallback);
        if (frozen.Quarantine is not null)
            foreach (var entry in frozen.Quarantine)
                if (!next.Data["quarantine"]!.AsArray().Any(old => JsonNode.DeepEquals(old, entry))) next.Data["quarantine"]!.AsArray().Add(entry?.DeepClone());
        next.Data["current"]!["source"] = visit.Local && current["source"]?.GetValue<string>() != "server" ? "local" : "server";
        next.SavedHere();
        var serverJson = next.Write(32, PlayerStorageDocument.ServerMaxBytes);
        string? clientJson = null;
        if (!ServerCharacters.Enabled)
        {
            try
            {
                clientJson = next.WriteCarried(SavesRuntime.WorldId, out var left);
                if (left > visit.Left)
                    SavesRuntime.Log(LogLevel.Warn, $"player-storage: {character}: {left} held stack(s) do not fit into the player's own copy beside the storage in use, and stay on this server only");
                visit.Left = left;
            }
            catch (InvalidDataException e)
            {
                _carriedBlocked[generation] = $"character {character}: carried storage unchanged: {e.Message}";
                Failed(_carriedBlocked[generation]);
            }
        }
        var bundle = owner.GetBundleRaw(Scope(character), Mod);
        // Seed once, including a missing durable copy; a later failed stage must never seed itself as committed.
        _committedServer.TryAdd(character, bundle.Keys.GetValueOrDefault(Key)?.Json);
        bundle.Keys[Key] = new WorldStore.Slot { Json = serverJson };
        if (!_pendingServer.TryGetValue(generation, out var serverPending)) _pendingServer[generation] = serverPending = [];
        serverPending[character] = serverJson;
        visit.Document = next;
        if (visit.First == 0) visit.First = generation;
        visit.LastQuarantine = frozen.Quarantine;
        EnsureBands(visit);
        if (!_pending.TryGetValue(generation, out var pending)) _pending[generation] = pending = [];
        if (clientJson is not null) pending[character] = clientJson;
        else pending.Remove(character);
        foreach (var older in _pending.Keys.OrderByDescending(g => g).Skip(2).ToArray())
        { _pending.Remove(older); _pendingServer.Remove(older); _carriedBlocked.Remove(older); }
    }

    // Only new rejections in this visit count. Both the document and native keep quarantine across
    // saves, and the player can equip and then remove another stack with the very same bytes.
    private static bool AllRejected(JsonObject current, JsonArray? quarantine, JsonArray? previous)
    {
        if (quarantine is not { Count: > 0 }) return false;
        static IEnumerable<(string?, string?)> Rows(JsonArray? rows) => (rows ?? []).OfType<JsonObject>()
            .Select(q => (q["storage"]?.GetValue<string>(), q["record"]?.GetValue<string>()));
        var failed = Rows(quarantine).CountBy(row => row).ToDictionary();
        foreach (var row in Rows(previous))
            if (failed.ContainsKey(row)) failed[row]--;
        var any = false;
        foreach (var (key, bag) in current["storages"]!.AsObject().Concat(current["parked"]!.AsObject()))
            foreach (var record in bag!["records"]!.AsArray())
            {
                // Native emits canonical Base64. v1 also accepts whitespace and noncanonical padding bits.
                var row = (key, Convert.ToBase64String(Convert.FromBase64String(record!["b64"]!.GetValue<string>())));
                if (failed.GetValueOrDefault(row) <= 0) return false;
                failed[row]--;
                any = true;
            }
        return any;
    }

    private static JsonObject PreserveParked(JsonObject previous, JsonObject captured)
    {
        var kept = (JsonObject)captured.DeepClone();
        foreach (var (key, value) in captured)
        {
            if (value is not JsonObject now || previous[key] is not JsonObject old) continue;
            var before = old["records"]!.AsArray();
            var after = now["records"]!.AsArray();
            static string Bytes(JsonNode? record) => record?["b64"]?.GetValue<string>() ?? "";
            var same = before.Select(Bytes).SequenceEqual(after.Select(Bytes));
            var merged = (JsonObject)old.DeepClone();
            merged["slots"] = now["slots"]!.DeepClone();
            // What is new on a free place of a held list lay in the storage until its mod stopped: it waits for that mod only.
            var places = before.Select(r => r?["s"]?.ToJsonString()).ToHashSet();
            var joined = PlayerStorageDocument.ParkReason(old) >= 16;
            JsonNode Row(JsonNode? r)
            {
                if (before.FirstOrDefault(o => Bytes(o) == Bytes(r)) is { } known) return known.DeepClone();
                var row = r!.DeepClone();
                if (joined && !places.Contains(row["s"]?.ToJsonString())) row["waits"] = 1;
                return row;
            }
            if (!same) merged["records"] = new JsonArray(after.Select(Row).ToArray());
            if (now["parkReason"] is { } held) merged["parkReason"] = held.DeepClone();
            else merged.Remove("parkReason");
            if (now["nativeParkReason"] is { } reason) merged["nativeParkReason"] = reason.DeepClone();
            else merged.Remove("nativeParkReason");
            kept[key] = merged;
        }
        foreach (var (key, value) in previous)
            if (!kept.ContainsKey(key) && value?["records"] is JsonArray { Count: 0 }) kept[key] = value.DeepClone();
        return kept;
    }

    private void EnsureBands(Visit visit)
    {
        var current = visit.Document.Data["current"]!;
        var keys = current["storages"]!.AsObject().Select(x => x.Key).Union(current["parked"]!.AsObject().Select(x => x.Key))
            .Union(Native?.Registrations.Keys ?? []).Order(StringComparer.Ordinal).ToArray();
        var bundle = owner.GetBundleRaw(Scope(visit.Character), Mod);
        var old = visit.Bands;
        if (old.Count == 0 && bundle.Keys.GetValueOrDefault("instanceBands")?.Json is { } json)
        {
            try { old = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? old; }
            catch (System.Text.Json.JsonException) { /* A damaged map never authorizes a guessed item match. */ }
        }
        var assigned = new Dictionary<string, int>(StringComparer.Ordinal);
        var used = new HashSet<int>();
        foreach (var key in keys)
            if (old.TryGetValue(key, out var band) && band is >= 0 and < MaxBands && used.Add(band)) assigned[key] = band;
        foreach (var key in keys)
            if (!assigned.ContainsKey(key))
            {
                var band = Enumerable.Range(0, MaxBands).FirstOrDefault(b => !used.Contains(b), -1);
                if (band < 0)
                {
                    // Not reachable within the document (128 keys) and registration (128 pages) limits; never a reason
                    // to stop a join or a save. The key's items are then kept with their holder, not the character.
                    SavesRuntime.Log(LogLevel.Warn, $"player-storage: {visit.Character}: no InstanceData band left for {key}");
                    continue;
                }
                used.Add(band);
                assigned[key] = band;
            }
        visit.Bands = assigned;
        bundle.Keys["instanceBands"] = new WorldStore.Slot { Json = System.Text.Json.JsonSerializer.Serialize(assigned) };
    }

    internal const int BandBase = 1024, BandWidth = 128, MaxBands = 256;

    /// <summary>Whether a character's InstanceData record in a storage band belongs to an item whose game record still
    /// waits in the storage document: parked (its mod is off, a hold) or quarantined. Such metadata must not age out
    /// with InstanceStore's missed sessions while the record it belongs to is kept.</summary>
    internal bool HoldsParked(CharacterKey character, int slot, ItemId item)
    {
        if (slot < BandBase || character.IsNone || character.IsAccountOnly) return false;
        var visit = _visits.GetValueOrDefault(character);
        var document = visit?.Document ?? Read(character);
        if (document is null) return false;
        if (document.ReadOnly) return true; // parked whole by an unsupported version: everything in it waits
        IReadOnlyDictionary<string, int>? bands = visit is { Bands.Count: > 0 } ? visit.Bands : null;
        if (bands is null && owner.FindBundle(Scope(character))?.Keys.GetValueOrDefault("instanceBands")?.Json is { } json)
        {
            try { bands = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(json); }
            catch (System.Text.Json.JsonException) { bands = null; }
        }
        var band = (slot - BandBase) / BandWidth;
        // Without a usable band map any parked key may be the item's: keep rather than lose.
        bool KeyOf(string key) => bands is null || !bands.ContainsKey(key) || bands[key] == band;
        static uint ItemOf(string? b64)
        {
            try { return b64 is null ? 0 : Convert.FromBase64String(b64) is { Length: >= 5 } b ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(1)) : 0; }
            catch (FormatException) { return 0; }
        }
        if (document.Data["current"]?["parked"] is JsonObject parked)
            foreach (var (key, bag) in parked)
                if (KeyOf(key) && bag?["records"] is JsonArray records && records.OfType<JsonObject>().Any(r => ItemOf(r["b64"]?.GetValue<string>()) == item.Value))
                    return true;
        return document.Data["quarantine"] is JsonArray quarantine && quarantine.OfType<JsonObject>().Any(q =>
            q["storage"]?.GetValueKind() == System.Text.Json.JsonValueKind.String && KeyOf(q["storage"]!.GetValue<string>())
            && q["record"]?.GetValueKind() == System.Text.Json.JsonValueKind.String && ItemOf(q["record"]!.GetValue<string>()) == item.Value);
    }

    private IEnumerable<(Visit Visit, string Key, EntityId Holder, int Offset)> InstanceHolders()
    {
        if (Native is null) yield break;
        foreach (var visit in _visits.Values.Where(v => v.Restored && !v.Document.ReadOnly))
        {
            foreach (var row in Native.InstanceHolders(visit.Player))
                if (!row.Holder.IsNone && visit.Bands.TryGetValue(row.Key, out var band))
                {
                    var offset = BandBase + band * BandWidth + (row.Temporary ? 64 : 0);
                    _instanceOwners[row.Holder.Value] = (visit.Player, offset);
                    yield return (visit, row.Key, row.Holder, offset);
                }
        }
    }

    internal void Housekeeping(CharacterKey character, EntityId player, string key, EntityId holder, bool parked)
    {
        if (holder.IsNone || !_visits.TryGetValue(character, out var visit) || visit.Player != player || visit.Document.ReadOnly) return;
        EnsureBands(visit);
        if (!visit.Bands.TryGetValue(key, out var band)) return;
        var offset = BandBase + band * BandWidth;
        // A retired ordinary holder has handle0 too. Its cached band wins; only an actual temporary row adds 64.
        if (_instanceOwners.TryGetValue(holder.Value, out var cached) && cached.Player == player) offset = cached.Offset;
        else if (Native?.InstanceHolders(player).Any(row => row.Holder == holder && row.Temporary) == true) offset += 64;
        _instanceOwners[holder.Value] = (player, offset);
        _ordinaryHolders.Remove(holder.Value);
        if (parked) owner.Instances.StorageParked(character, player, holder, offset, key);
        else owner.Instances.StorageRestored(character, player);
    }

    internal InstancePlace NormalizeInstance(InstancePlace place)
    {
        if (_instanceOwners.TryGetValue(place.Holder.Value, out var cached)) return new(cached.Player, cached.Offset + place.FlatSlot);
        if (_ordinaryHolders.Contains(place.Holder.Value)) return place;
        foreach (var row in InstanceHolders())
            if (row.Holder == place.Holder) return new(row.Visit.Player, row.Offset + place.FlatSlot);
        _ordinaryHolders.Add(place.Holder.Value);
        return place;
    }

    internal IReadOnlyList<EntityId> InstanceParts(EntityId player) => new[] { player }
        .Concat(InstanceHolders().Where(h => h.Visit.Player == player).Select(h => h.Holder)).Distinct().ToArray();

    internal bool InstancesReady(EntityId player)
    {
        if (Native is null) return true;
        var visit = _visits.Values.FirstOrDefault(v => v.Player == player);
        if (visit is null) return Native.WitnessOf(player) is null;
        if (visit.Document.ReadOnly) return true; // no storage instantiated on this session
        var parked = visit.Document.Data["current"]!["parked"]!;
        return visit.Restored && Native.Registrations.Keys.Where(key => parked[key]?["parkReason"] is null).All(Native.Holders(player).ContainsKey);
    }

    internal void Committed(uint generation)
    {
        PollWrites();
        if (!_pending.TryGetValue(generation, out var pending)) return;
        if (!_stages.TryGetValue(generation, out var stage) || !Volatile.Read(ref stage.Written))
        {
            // Durability as before in both cases: the pairs stay in memory, nothing undurable is carried, the next save retries.
            if (stage is not null && !_unwritten.Contains(generation))
            {
                // The world write's bounded wait ran out while the writer still had this staging queued or being written: a
                // delay, not a failure (since 0.2.0-dev.31.5). Said once per world session and summed up; it becomes a failure
                // when its staging cannot be written (PollWrites) or is still not on disk after DurabilityLag.StuckAfter.
                Say(Lag.Late(generation, stage));
                _ahead[generation] = stage;
                while (_ahead.Count > 8) _ahead.Remove(_ahead.Keys.Min());
                return;
            }
            Failed($"world generation {generation} completed before storage became durable ({(stage is null ? "no staging of it was tracked" : "its staging could not be written")})");
            return;
        }
        PollWrites();  // an earlier staging that landed since: its leavers' pairs go before they are dropped below
        _pending.Remove(generation);
        if (_pendingServer.Remove(generation, out var serverDocuments))
            foreach (var (character, json) in serverDocuments)
            {
                _committedServer[character] = json;
                _resetScopes.Remove(Scope(character));
            }
        if (_carriedBlocked.Remove(generation, out var blocked)) Failed(blocked);
        else Failure = null;
        ReportCapability();
        foreach (var (character, json) in pending)
        {
            _committed[character] = json;
            _landed.Remove(character);  // an older one
        }
        foreach (var older in _pending.Keys.Where(g => g < generation).ToArray())
        { _pending.Remove(older); _pendingServer.Remove(older); _carriedBlocked.Remove(older); }
        _unwritten.RemoveWhere(g => g <= generation);
    }
}
