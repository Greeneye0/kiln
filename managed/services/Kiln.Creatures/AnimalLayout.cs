// SPDX-License-Identifier: MIT
// Where the game keeps a tamed animal's needs, feeders, bed and home, read from the running build's own reflection
// (kiln.types), never a fixed offset; and the edits Animals makes to them, as pure functions over the component bytes
// (the unit tests run them on byte arrays). The game side: docs/re/creatures.md "Tamed animals" (server 27235125).
//
// DynamicAnimal (per entity, not saved): state; hungerState {foodTargets[8], foodSourceQueryInfo {status, queryId},
//   pathfindingQuery {status, queryId}, currentPathfindingIndex}; unreachableBeds[4] {entityId, lastCheckTime};
//   bedSearched; nextSearchBedTime.
// AnimalSaved (saved): spawnPosition (the home every search is centred on), willConsumeFood, needs (keen::animal::Needs
//   bits: a set bit is an unmet need; NetworkAnimal sends it to players).
// NpcCommon (per entity, not saved): queryId (the bed and target search's range query), currentTargetId, bedId (the
//   animal's side of the bed link), previousTargetId (the last target a search found; the next search skips it).
// DynamicAnimalTarget (per bed/feeder): isAvailable, associatedAnimal (the bed's side of the link).
// AnimalTarget and Animal: template data (kinds served, bed/feeder flags; the animal's type and search radii).
using System.Buffers.Binary;
using System.Numerics;

namespace Kiln;

internal sealed record AnimalLayout
{
    // query status values of keen::animal::AnimalQueryStatus (Idle 0, Requested 1, WaitForResult 2, Canceled 3); Resolve
    // checks them by name on the running build, and a build whose numbers differ gets no layout (Animals off, with the reason)
    // kiln-game-value: kiln.types keen::animal::AnimalQueryStatus.Idle, keen::animal::AnimalQueryStatus.WaitForResult, keen::animal::AnimalQueryStatus.Canceled
    internal const byte QueryIdle = 0, QueryWait = 2, QueryCancel = 3;

    // DynamicAnimal
    public int DynSize, State, FoodTargets, FoodTargetCount, FoodQueryStatus, FoodQueryId, PathQueryStatus, PathQueryId,
        PathIndex, Unreachable, UnreachableCount, UnreachableStride, BedSearched, NextBedSearch;
    // AnimalSaved
    public int SavedSize, Home, WillEat, Needs;
    // NpcCommon
    public int CommonSize, CommonQueryId, TargetId, BedId, PreviousTargetId;
    // DynamicAnimalTarget
    public int TargetSize, Available, Occupant;
    // AnimalTarget (template)
    public int TargetTplSize, IsBed, IsFood, Kinds;
    // Animal (template; optional: kind and radii read 0 without it)
    public int AnimalTplSize = -1, Type = -1, TargetRadius = -1, BedRadius = -1;
    // DynamicShelter (optional)
    public int ShelterSize = -1, Sheltered = -1, ShelterSet = -1;
    // the game's enums, by value
    public string[] StateNames = [], KindNames = [];
    public int ShelterBit = 0, SleepBit = 1, FoodBit = 2;

    /// <summary>The layout of the running build from kiln.types, or null with the reason.</summary>
    internal static AnimalLayout? Resolve(Func<string, GameType?> find, out string why)
    {
        try
        {
            var dyn = Need(find, "keen::ecs::DynamicAnimal");
            var saved = Need(find, "keen::ecs::AnimalSaved");
            var common = Need(find, "keen::ecs::NpcCommon");
            var target = Need(find, "keen::ecs::DynamicAnimalTarget");
            var tpl = Need(find, "keen::ecs::AnimalTarget");
            var (foodTargets, foodType) = Path(dyn, "hungerState.foodTargets");
            var (unreachable, unreachableType) = Path(dyn, "unreachableBeds");
            var l = new AnimalLayout
            {
                DynSize = dyn.Size,
                State = Path(dyn, "state").Offset,
                FoodTargets = foodTargets,
                FoodTargetCount = Array(foodType, 4, "hungerState.foodTargets"),
                FoodQueryStatus = Path(dyn, "hungerState.foodSourceQueryInfo.status").Offset,
                FoodQueryId = Path(dyn, "hungerState.foodSourceQueryInfo.queryId").Offset,
                PathQueryStatus = Path(dyn, "hungerState.pathfindingQuery.status").Offset,
                PathQueryId = Path(dyn, "hungerState.pathfindingQuery.queryId").Offset,
                PathIndex = Path(dyn, "hungerState.currentPathfindingIndex").Offset,
                Unreachable = unreachable,
                UnreachableCount = unreachableType.ArrayLength,
                UnreachableStride = unreachableType.Inner?.Size ?? 0,
                BedSearched = Path(dyn, "bedSearched").Offset,
                NextBedSearch = Path(dyn, "nextSearchBedTime").Offset,
                SavedSize = saved.Size,
                Home = Path(saved, "spawnPosition").Offset,
                WillEat = Path(saved, "willConsumeFood").Offset,
                Needs = Path(saved, "needs").Offset,
                CommonSize = common.Size,
                CommonQueryId = Path(common, "queryId").Offset,
                TargetId = Path(common, "currentTargetId").Offset,
                BedId = Path(common, "bedId").Offset,
                PreviousTargetId = Path(common, "previousTargetId").Offset,
                TargetSize = target.Size,
                Available = Path(target, "isAvailable").Offset,
                Occupant = Path(target, "associatedAnimal").Offset,
                TargetTplSize = tpl.Size,
                IsBed = Path(tpl, "setup.isBed").Offset,
                IsFood = Path(tpl, "setup.isFood").Offset,
                Kinds = Path(tpl, "types").Offset,
            };
            if (l.UnreachableStride < 8 || Path(unreachableType.Inner!, "entityId").Offset != 0)
                throw new InvalidOperationException("unreachableBeds is not an array of entity entries");
            if (find("keen::ecs::Animal") is { Kind: GameTypeKind.Struct } animal)
            {
                l.AnimalTplSize = animal.Size;
                l.Type = Path(animal, "type").Offset;
                l.TargetRadius = Path(animal, "searchTargetSetup.targetRadius").Offset;
                l.BedRadius = Path(animal, "searchTargetSetup.bedRadius").Offset;
                l.KindNames = Names(find("keen::animal::Type"));
            }
            if (find("keen::ecs::DynamicShelter") is { Kind: GameTypeKind.Struct } shelter)
            {
                l.ShelterSize = shelter.Size;
                l.Sheltered = Path(shelter, "sheltered").Offset;
                l.ShelterSet = Path(shelter, "shelterStateSet").Offset;
            }
            l.StateNames = Names(find("keen::animal::State"));
            // the query status numbers Reset's edits write and read must be this build's
            if (find("keen::animal::AnimalQueryStatus") is not { } status || !QueryStatusMatches(status.EnumValues))
                throw new InvalidOperationException(
                    $"keen::animal::AnimalQueryStatus is not Idle {QueryIdle}, WaitForResult {QueryWait}, Canceled {QueryCancel} on this build");
            if (find("keen::animal::Needs") is { } needs)
                foreach (var (name, value) in needs.EnumValues)
                {
                    if (value is < 0 or > 7) continue;
                    switch (name)
                    {
                        case "Shelter": l.ShelterBit = (int)value; break;
                        case "Sleep": l.SleepBit = (int)value; break;
                        case "Food": l.FoodBit = (int)value; break;
                    }
                }
            why = "";
            return l;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            why = $"the game's reflection does not have the tamed animals' layout this Kiln knows: {e.Message}";
            return null;
        }
    }

    /// <summary>True when a build's keen::animal::AnimalQueryStatus has the numbers Reset writes and reads
    /// (<see cref="QueryIdle"/>, <see cref="QueryWait"/>, <see cref="QueryCancel"/>), by name.</summary>
    internal static bool QueryStatusMatches(IReadOnlyList<(string Name, long Value)> values) =>
        HasValue(values, "Idle", QueryIdle) && HasValue(values, "WaitForResult", QueryWait) && HasValue(values, "Canceled", QueryCancel);

    private static bool HasValue(IReadOnlyList<(string Name, long Value)> values, string name, byte value)
    {
        foreach (var (n, v) in values)
            if (n == name) return v == value;
        return false;
    }

    private static GameType Need(Func<string, GameType?> find, string name) =>
        find(name) is { Kind: GameTypeKind.Struct } t ? t : throw new InvalidOperationException($"no type {name}");

    private static (int Offset, GameType Type) Path(GameType root, string path)
    {
        var t = root.Resolved;
        var off = 0;
        foreach (var part in path.Split('.'))
        {
            var f = t.Field(part) ?? throw new InvalidOperationException($"{root.Name} has no field {path}");
            off += f.Offset;
            t = f.Type.Resolved;
        }
        if (off < 0 || off + Math.Max(t.Size, 1) > root.Size) throw new InvalidOperationException($"{root.Name}.{path} lies outside it");
        return (off, t);
    }

    private static int Array(GameType t, int elementSize, string path) =>
        t.Kind == GameTypeKind.StaticArray && t.Inner is { Size: var s } && s == elementSize && t.ArrayLength > 0
            ? t.ArrayLength
            : throw new InvalidOperationException($"{path} is not an array of {elementSize}-byte values");

    private static string[] Names(GameType? e)
    {
        if (e is null) return [];
        var max = e.EnumValues.Where(v => v.Value is >= 0 and < 256).Select(v => (int)v.Value).DefaultIfEmpty(-1).Max();
        var names = new string[max + 1];
        for (var i = 0; i < names.Length; i++) names[i] = "";
        foreach (var (name, value) in e.EnumValues)
            if (value is >= 0 and < 256) names[value] = name;
        return names;
    }

    // ---- reads ----

    internal static uint U32(ReadOnlySpan<byte> b, int at) => at >= 0 && at + 4 <= b.Length ? BinaryPrimitives.ReadUInt32LittleEndian(b[at..]) : 0;
    internal static byte U8(ReadOnlySpan<byte> b, int at) => at >= 0 && at < b.Length ? b[at] : (byte)0;
    private static ushort U16(ReadOnlySpan<byte> b, int at) => at >= 0 && at + 2 <= b.Length ? BinaryPrimitives.ReadUInt16LittleEndian(b[at..]) : (ushort)0;
    private static float F32(ReadOnlySpan<byte> b, int at) => at >= 0 && at + 4 <= b.Length ? BinaryPrimitives.ReadSingleLittleEndian(b[at..]) : 0;

    /// <summary>The game's kinds test (its feeder and bed searches): a mask of 0 serves all; else the kind's own bit, the
    /// FarmAnimal bit (2) for kinds 2 to 9, the Pet bit (10) for kinds above 9.</summary>
    internal static bool Serves(int mask, int kind) =>
        mask == 0 || (kind is >= 0 and < 16 && ((mask >> kind) & 1) != 0) ||
        ((mask & (1 << 2)) != 0 && kind is >= 2 and <= 9) || ((mask & (1 << 10)) != 0 && kind > 9);

    internal AnimalNeeds NeedsOf(byte raw) =>
        (((raw >> ShelterBit) & 1) != 0 ? AnimalNeeds.Shelter : 0) | (((raw >> SleepBit) & 1) != 0 ? AnimalNeeds.Sleep : 0) |
        (((raw >> FoodBit) & 1) != 0 ? AnimalNeeds.Food : 0);

    private static T ByName<T>(string[] names, int value, T unknown) where T : struct, Enum =>
        value >= 0 && value < names.Length && Enum.TryParse<T>(names[value], out var v) && Enum.IsDefined(v) ? v : unknown;

    internal AnimalKind KindOf(int raw) => ByName(KindNames, raw, AnimalKind.Unknown);

    internal string KindNameOf(int raw) => raw >= 0 && raw < KindNames.Length ? ReadableKind(KindNames[raw]) : "";

    // A kind's readable name for players: the game's enum name split into words ("SandDigger" is "Sand Digger",
    // kiln#354). The game ships no display text for animal kinds, so this derived form is the name a player reads.
    private static string ReadableKind(string kindName) => kindName.Length > 0 ? DisplayNames.FromDebugName(kindName) : "";

    /// <summary>The kinds a target's mask names, by the game's names.</summary>
    internal IReadOnlyList<AnimalKind> KindsOf(int mask)
    {
        var list = new List<AnimalKind>();
        for (var i = 0; i < 16; i++)
            if (((mask >> i) & 1) != 0) list.Add(KindOf(i));
        return list;
    }

    internal static AnimalSearch SearchOf(byte food, byte path) =>
        food == QueryCancel || path == QueryCancel ? AnimalSearch.Ending
        : food != QueryIdle || path != QueryIdle ? AnimalSearch.Running
        : AnimalSearch.Idle;

    /// <summary>An animal from its components' bytes (empty spans: not there). The names are the caller's;
    /// <paramref name="animalItem"/> is the name of the animal's own gated animal item (kiln#354), null when it has none.</summary>
    internal AnimalInfo ReadAnimal(EntityId entity, ReadOnlySpan<byte> dyn, ReadOnlySpan<byte> saved, ReadOnlySpan<byte> common,
        ReadOnlySpan<byte> animalTpl, bool baby, string displayName, DisplayNameSource source, Guid? template, string? templateName,
        (string Name, DisplayNameSource Source, ItemId Item)? animalItem = null)
    {
        var feeders = new List<EntityId>(FoodTargetCount);
        for (var i = 0; i < FoodTargetCount; i++)
            if (U32(dyn, FoodTargets + 4 * i) is var f and not 0) feeders.Add(new EntityId(f));
        var unreachable = new List<EntityId>(UnreachableCount);
        for (var i = 0; i < UnreachableCount; i++)
            if (U32(dyn, Unreachable + UnreachableStride * i) is var u and not 0) unreachable.Add(new EntityId(u));
        WorldPosition? home = null;
        if (Home >= 0 && Home + 12 <= saved.Length)
        {
            var h = new Vector3(F32(saved, Home), F32(saved, Home + 4), F32(saved, Home + 8));
            if (h != Vector3.Zero) home = new WorldPosition(h.X, h.Y, h.Z);
        }
        var kind = Type >= 0 && animalTpl.Length > Type ? animalTpl[Type] : -1;
        var kindName = kind < 0 ? "" : KindNameOf(kind);
        // kiln#354: the player-facing name is the gated animal item's game name, else the readable kind name; the
        // template chain's derived helper text never names a tamed animal. (Defensive: with neither an item nor a kind
        // the chain's name stays, so DisplayName is never empty.)
        (string Name, DisplayNameSource Source) named;
        ItemId item;
        if (animalItem is { } ai) { named = (ai.Name, ai.Source); item = ai.Item; }
        else if (kindName.Length > 0) { named = (kindName, DisplayNameSource.Derived); item = ItemId.None; }
        else { named = (displayName, source); item = ItemId.None; }
        return new AnimalInfo
        {
            Entity = entity, Template = template, TemplateName = templateName,
            DisplayName = named.Name, DisplayNameSource = named.Source, Item = item,
            RawKind = kind, Kind = kind < 0 ? AnimalKind.Unknown : KindOf(kind), KindName = kindName,
            IsPet = kind > 9, Baby = baby,
            State = dyn.Length > State ? ByName(StateNames, dyn[State], AnimalState.Unknown) : AnimalState.Unknown,
            Needs = NeedsOf(U8(saved, Needs)), MealDue = U8(saved, WillEat) != 0,
            Feeders = feeders, FeederSearch = SearchOf(U8(dyn, FoodQueryStatus), U8(dyn, PathQueryStatus)),
            Bed = new EntityId(U32(common, BedId)), UnreachableBeds = unreachable, Target = new EntityId(U32(common, TargetId)),
            Home = home, BedRadius = F32(animalTpl, BedRadius), SearchRadius = F32(animalTpl, TargetRadius),
        };
    }

    /// <summary>A bed or feeder from its bytes (<paramref name="shelter"/> empty: it has no shelter check;
    /// <paramref name="food"/> the item its template's collection lists, read by the caller — the slots live past the
    /// component's bytes, in the template resource).</summary>
    internal AnimalTargetInfo ReadTarget(EntityId entity, ReadOnlySpan<byte> dyn, ReadOnlySpan<byte> tpl, ReadOnlySpan<byte> shelter,
        WorldPosition? position, string displayName, DisplayNameSource source, Guid? template, string? templateName, ItemId food)
    {
        var mask = U16(tpl, Kinds);
        bool? sheltered = Sheltered >= 0 && shelter.Length > Math.Max(Sheltered, ShelterSet) && shelter[ShelterSet] != 0
            ? shelter[Sheltered] != 0 : null;
        return new AnimalTargetInfo
        {
            Entity = entity, Template = template, TemplateName = templateName, DisplayName = displayName, DisplayNameSource = source,
            IsBed = U8(tpl, IsBed) != 0, IsFood = U8(tpl, IsFood) != 0, RawKinds = mask, Kinds = KindsOf(mask), FoodItem = food,
            Available = U8(dyn, Available) != 0, Occupant = new EntityId(U32(dyn, Occupant)), Position = position, Sheltered = sheltered,
        };
    }

    // ---- edits (run inside the game's step on the live bytes; they touch nothing else) ----

    private static void Put(Span<byte> b, int at, uint v) { if (at >= 0 && at + 4 <= b.Length) BinaryPrimitives.WriteUInt32LittleEndian(b[at..], v); }
    private static void Put(Span<byte> b, int at, byte v) { if (at >= 0 && at < b.Length) b[at] = v; }

    /// <summary>Reset's first edit of DynamicAnimal: the beds it could not reach are forgotten and it may look for a bed
    /// at once; a feeder search or path check that runs is ended the game's own way (status Canceled with its query id:
    /// the game's food program cancels the query, clears the id and goes idle).</summary>
    internal void ResetSearches(Span<byte> dyn)
    {
        for (var i = 0; i < UnreachableCount; i++)
        {
            var at = Unreachable + UnreachableStride * i;
            if (at >= 0 && at + UnreachableStride <= dyn.Length) dyn.Slice(at, UnreachableStride).Clear();
        }
        Put(dyn, BedSearched, (byte)0);
        if (NextBedSearch >= 0 && NextBedSearch + 8 <= dyn.Length) dyn.Slice(NextBedSearch, 8).Clear();
        CancelFeederSearch(dyn, 0, 0);
    }

    /// <summary>Ends a running feeder search or path check the game's own way: status Canceled on a query that has an id
    /// (only <paramref name="food"/> / <paramref name="path"/> when not 0: a query the game already replaced is left
    /// alone). The game's food program cancels it at its next step (a range or path query cancel), clears the id and
    /// sets the status idle.</summary>
    internal void CancelFeederSearch(Span<byte> dyn, uint food, uint path)
    {
        if (U32(dyn, FoodQueryId) is var f and not 0 && (food == 0 || f == food)) Put(dyn, FoodQueryStatus, QueryCancel);
        if (U32(dyn, PathQueryId) is var p and not 0 && (path == 0 || p == path)) Put(dyn, PathQueryStatus, QueryCancel);
    }

    /// <summary>Hands the bed and target search's range query <paramref name="query"/> to the game's own cancel: when the
    /// feeder search's query slot is free (no id, not waiting), it takes the query with status Canceled, and the game's
    /// food program cancels it at its next step exactly as the bed search would (the same range query cancel, for the
    /// same animal), clears the id and goes idle. False when the slot is busy: nothing is changed.</summary>
    internal bool HandOffQuery(Span<byte> dyn, uint query)
    {
        if (query == 0 || U32(dyn, FoodQueryId) != 0 || U8(dyn, FoodQueryStatus) == QueryWait) return false;
        Put(dyn, FoodQueryId, query);
        Put(dyn, FoodQueryStatus, QueryCancel);
        return true;
    }

    /// <summary>Starts a feeder search the game's own way (its periodic trigger sets the food query's status to
    /// WaitForResult; with no id the game asks a new range query at its next step), only when none runs or ends now.</summary>
    internal void StartFeederSearch(Span<byte> dyn)
    {
        if (U32(dyn, FoodQueryId) != 0 || U8(dyn, FoodQueryStatus) != QueryIdle || U8(dyn, PathQueryStatus) == QueryWait) return;
        Put(dyn, FoodQueryStatus, QueryWait);
        Put(dyn, PathQueryStatus, QueryIdle);
        Put(dyn, PathIndex, (byte)0);
    }

    /// <summary>Reset's and the bed calls' edit of NpcCommon: the bed becomes <paramref name="bed"/> (0: none) unless
    /// <paramref name="setBed"/> is false, and a current target in <paramref name="drop"/> is let go. With
    /// <paramref name="newSearch"/> (Reset) the target the bed and target search found last is no longer skipped. The
    /// search's own query id is not touched here: Reset hands it to the game's cancel first (<see cref="DropQuery"/>).</summary>
    internal void SetLinks(Span<byte> common, bool setBed, uint bed, IReadOnlySet<uint> drop, bool newSearch = false)
    {
        if (setBed) Put(common, BedId, bed);
        if (U32(common, TargetId) is var t and not 0 && drop.Contains(t)) Put(common, TargetId, 0u);
        if (newSearch) Put(common, PreviousTargetId, 0u);
    }

    /// <summary>After the game took <paramref name="query"/> to cancel it: the bed and target search forgets it (only if it
    /// still names it), so its next search asks a new range query, as on a new entity.</summary>
    internal void DropQuery(Span<byte> common, uint query)
    {
        if (query != 0 && U32(common, CommonQueryId) == query) Put(common, CommonQueryId, 0u);
    }

    /// <summary>The displaced animal's edit of NpcCommon: it loses <paramref name="bed"/> (only if it still has it).</summary>
    internal void LoseBed(Span<byte> common, uint bed)
    {
        if (U32(common, BedId) == bed) Put(common, BedId, 0u);
        if (U32(common, TargetId) == bed) Put(common, TargetId, 0u);
    }

    /// <summary>A bed's or feeder's edit: its occupant becomes <paramref name="to"/>, only if it is
    /// <paramref name="from"/> now (<c>null</c>: whoever it is).</summary>
    internal void SetOccupant(Span<byte> target, uint? from, uint to)
    {
        if (from is { } f && U32(target, Occupant) != f) return;
        Put(target, Occupant, to);
    }

    /// <summary>SetHome's edit of AnimalSaved.</summary>
    internal void SetHome(Span<byte> saved, Vector3 home)
    {
        if (Home < 0 || Home + 12 > saved.Length) return;
        BinaryPrimitives.WriteSingleLittleEndian(saved[Home..], home.X);
        BinaryPrimitives.WriteSingleLittleEndian(saved[(Home + 4)..], home.Y);
        BinaryPrimitives.WriteSingleLittleEndian(saved[(Home + 8)..], home.Z);
    }
}
