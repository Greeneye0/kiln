// SPDX-License-Identifier: MIT
// Reads what players are seen in (SeenGear.cs). While a mod listens it looks at every player each 4th step: one copy of the
// Equipment component, the worn slots and three state bits. The wing is no row of Equipment: it is an entity the server
// makes 0.15 s into a glide, with the player as its parent, so it is searched for once a glide runs and then only checked.
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Kiln;

/// <summary>One drawn thing: its item, its entity (None: drawn on the body) and the slot of the body it hangs on.</summary>
internal readonly record struct SeenRow(uint Item, EntityId Entity, Slot? Hangs);

/// <summary>What was read of one player. Reused from player to player.</summary>
internal sealed class SeenFacts
{
    internal const int Places = 7;  // Head..Feet, Shield, MainHand: the numbers of VisualSlot
    public bool Invisible;
    public PlayerGearSlots Shown;
    /// <summary>A bit per place that is hidden (Equipment.visualMask).</summary>
    public uint Hidden;
    /// <summary>Per armour place the vanity piece, else the armour; null when only the drawn row can tell.</summary>
    public readonly uint?[] Worn = new uint?[5];
    public readonly SeenRow[] Rows = new SeenRow[Places];
    /// <summary>False: whether a wing is there can't be told.</summary>
    public bool WingKnown;
    public SeenRow? Wing;

    public void Clear()
    {
        Invisible = false;
        Shown = PlayerGearSlots.All;
        Hidden = 0;
        Array.Clear(Worn);
        Array.Clear(Rows);
        WingKnown = false;
        Wing = null;
    }
}

internal interface ISeenGearHost
{
    /// <summary>The world this side reads; 0 while there is none. Another number is another world.</summary>
    ulong Session { get; }
    /// <summary>The players that can be read here now.</summary>
    void Players(List<EntityId> into);
    /// <summary>Reads <paramref name="player"/>; false when that isn't possible now. The wing only with
    /// <paramref name="wing"/>.</summary>
    bool Read(EntityId player, bool gear, bool wing, SeenFacts into);
    VisualOverride? Effective(EntityId player, VisualSlot slot);
}

internal static class SeenGearWatch
{
    internal const int Slots = 9, Every = 4;
    /// <summary>A player whose body can't be read for a moment (it loads, it respawns) keeps what was seen this many
    /// looks.</summary>
    internal const int Patience = 3;

    private sealed class Track
    {
        public readonly SeenGear[] Seen = new SeenGear[Slots];
        public int Misses;
        public bool Here;
    }

    private static readonly object Gate = new();
    private static IDisposable? _tick;
    private static readonly Dictionary<EntityId, Track> Tracks = [];
    private static readonly List<EntityId> Found = [];
    private static readonly List<SeenGearChangedEvent> Changes = [];
    private static readonly SeenFacts Facts = new();
    private static ISeenGearHost _host = LiveSeenGearHost.Instance;
    private static ulong _session;
    private static int _wait;

    internal static void Start()
    {
        lock (Gate) _tick ??= ServiceTick.Add("kiln.visuals seen gear", Pump);
    }

    internal static void Reset(ISeenGearHost? host = null)
    {
        Forget();  // the tick stays: the event's type starts it once in a process, and a kit has many games in one
        _host = host ?? LiveSeenGearHost.Instance;
        LiveSeenGearHost.Instance.Reset();
    }

    private static void Forget()
    {
        Tracks.Clear();
        _session = 0;
        _wait = 0;
    }

    /// <summary>A look changed: the next step looks, not the fourth.</summary>
    internal static void Hurry() => Volatile.Write(ref _wait, 0);

    // The game's eight slots by their number, then Kiln's own.
    private static VisualSlot SlotAt(int i) => i < Slots - 1 ? (VisualSlot)i : VisualSlot.Cloak;

    internal static SeenGear Read(EntityId player, VisualSlot slot)
    {
        var wing = slot == VisualSlot.Glider;
        var cloak = slot == VisualSlot.Cloak;
        if (player.IsNone || (int)slot >= Slots - 1 && !cloak || _host.Session == 0) return Unknown(slot);
        Facts.Clear();
        return _host.Read(player, !wing && !cloak, wing, Facts) ? Choose(slot, player, Facts, _host.Effective(player, slot)) : Unknown(slot);
    }

    internal static SeenGear Unknown(VisualSlot slot) => new(slot, SeenGearState.Unknown, default, default, default, default);
    private static SeenGear Empty(VisualSlot slot) => new(slot, SeenGearState.Empty, default, default, default, default);

    // Where an effect on a piece goes when the piece itself doesn't say: the part of the body it covers.
    private static Slot PlaceOf(VisualSlot slot) => slot switch
    {
        VisualSlot.Head => Slot.Head,
        VisualSlot.UpperBody => Slot.Chest,
        VisualSlot.LowerBody => Slot.Pelvis,
        VisualSlot.Feet => Slot.FootR,
        VisualSlot.Shield => Slot.ArmL,
        VisualSlot.Glider => Slot.Root,
        _ => Slot.HandR,
    };

    private static PlayerGearSlots FlagOf(VisualSlot slot) => slot switch
    {
        VisualSlot.Head => PlayerGearSlots.Helmet,
        VisualSlot.UpperBody => PlayerGearSlots.UpperBody,
        VisualSlot.Arms => PlayerGearSlots.Gloves,
        VisualSlot.LowerBody => PlayerGearSlots.LowerBody,
        VisualSlot.Feet => PlayerGearSlots.Feet,
        _ => PlayerGearSlots.None,
    };

    internal static SeenGear Choose(VisualSlot slot, EntityId player, SeenFacts f, VisualOverride? changed)
    {
        if (slot == VisualSlot.Glider)
        {
            if (!f.WingKnown) return Unknown(slot);
            // The wing that hangs there is what the players see, whatever is worn or chosen since the glide began.
            return f.Wing is { } wing && !f.Invisible
                ? new(slot, SeenGearState.OwnEntity, new ItemId(wing.Item), wing.Entity, wing.Entity, Slot.Root)
                : Empty(slot);
        }
        // The game knows no cloak: what Kiln shows is all there is.
        if (slot == VisualSlot.Cloak)
            return !f.Invisible && changed is { Hidden: false, Item: { IsNone: false } cloak }
                ? new(slot, SeenGearState.OnBody, cloak, player, player, Slot.Chest) : Empty(slot);
        var place = (int)slot;
        var row = f.Rows[place];
        if (f.Invisible || (f.Hidden & (1u << place)) != 0 || changed is { Hidden: true }) return Empty(slot);
        var item = row.Item;
        if (place < f.Worn.Length)
        {
            if ((f.Shown & FlagOf(slot)) == 0) return Empty(slot);
            // A known empty slot wins over a row left from the last draw (as the worn effects of cosmetics do).
            item = f.Worn[place] ?? row.Item;
        }
        if (changed is { Item: { } other } look && (item != 0 || (look.Flags & VisualOverrideFlags.ApplyWhenEmpty) != 0)) item = other.Value;
        if (item == 0) return Empty(slot);
        var own = !row.Entity.IsNone;
        return new(slot, own ? SeenGearState.OwnEntity : SeenGearState.OnBody, new ItemId(item), own ? row.Entity : player, player,
            row.Hangs ?? PlaceOf(slot));
    }

    private static void Pump(in TickInfo tick)
    {
        if (!Events.HasSubscribers<SeenGearChangedEvent>())
        {
            if (Tracks.Count != 0) Forget();
            return;
        }
        if (_wait > 0 && --_wait > 0) return;
        _wait = Every;
        Look();
        foreach (var change in Changes) Events.Post(change);
        Changes.Clear();
    }

    /// <summary>Reads every player and gives what changed since the last look.</summary>
    internal static IReadOnlyList<SeenGearChangedEvent> Look()
    {
        Changes.Clear();
        var session = _host.Session;
        if (session != _session)
        {
            // Another world: its players' numbers may be the same ones. What was in the old one is gone without a word.
            Tracks.Clear();
            _session = session;
        }
        Found.Clear();
        if (session != 0) _host.Players(Found);
        foreach (var track in Tracks.Values) track.Here = false;
        foreach (var player in Found)
        {
            if (player.IsNone) continue;
            Facts.Clear();
            var read = _host.Read(player, true, true, Facts);
            ref var known = ref CollectionsMarshal.GetValueRefOrAddDefault(Tracks, player, out var old);
            if (!old)
            {
                known = new Track();
                for (var i = 0; i < Slots; i++) known.Seen[i] = Unknown(SlotAt(i));
            }
            var track = known!;
            track.Here = true;
            if (!read)
            {
                if (++track.Misses <= Patience) continue;
                Tell(player, track, null);
                continue;
            }
            track.Misses = 0;
            Tell(player, track, Facts);
        }
        List<EntityId>? gone = null;
        foreach (var (player, track) in Tracks)
        {
            if (track.Here) continue;
            Tell(player, track, null);
            (gone ??= []).Add(player);
        }
        if (gone != null)
            foreach (var player in gone) Tracks.Remove(player);
        return Changes;
    }

    private static void Tell(EntityId player, Track track, SeenFacts? facts)
    {
        for (var i = 0; i < Slots; i++)
        {
            var slot = SlotAt(i);
            var now = facts == null ? Unknown(slot) : Choose(slot, player, facts, _host.Effective(player, slot));
            var before = track.Seen[i];
            if (now == before) continue;
            track.Seen[i] = now;
            if (now.IsShown || before.IsShown) Changes.Add(new SeenGearChangedEvent(player, before, now));
        }
    }
}

/// <summary>The game: the server's world on a dedicated server and a host, the client's on a joined client.</summary>
internal sealed class LiveSeenGearHost : ISeenGearHost
{
    internal static readonly LiveSeenGearHost Instance = new();

    /// <summary>Where the things are in keen::ecs::Equipment. First is the row of the head; the rows of VisualEquippedItems are
    /// fifteen body parts, five armour places, two rings, the shield and the main hand (docs/re/building.md 3.2).</summary>
    internal readonly record struct Layout(int Size, int Mask, int Start, int Stride, int Item, int Entity)
    {
        internal const int Rows = 24, FirstArmour = 15, Shield = 22, MainHand = 23;
        internal static int RowOf(int place) => place < 5 ? FirstArmour + place : place == (int)VisualSlot.Shield ? Shield : MainHand;

        internal static Layout? Resolve()
        {
            if (GameTypes.Find("keen::ecs::Equipment") is not { } type || type.Field("visualMask") is not { Type.Size: 4 } mask ||
                type.Field("equipmentVisuals") is not { } field ||
                field.Type.Resolved is not { ArrayLength: Rows, Inner.Resolved: { Size: > 0 } row } ||
                row.Field("itemInstance") is not { } stack || stack.Type.Resolved.Field("itemId") is not { Type.Size: 4 } item ||
                row.Field("entityId") is not { Type.Size: 4 } entity ||
                field.Offset + (long)Rows * row.Size > type.Size || mask.Offset > type.Size - 4 ||
                stack.Offset + item.Offset > row.Size - 4 || entity.Offset > row.Size - 4) return null;
            return new(type.Size, mask.Offset, field.Offset, row.Size, stack.Offset + item.Offset, entity.Offset);
        }

        internal void Fill(ReadOnlySpan<byte> equipment, SeenFacts into)
        {
            var hidden = ReadUInt32LittleEndian(equipment[Mask..]);
            for (var place = 0; place < SeenFacts.Places; place++)
            {
                var row = RowOf(place);
                if ((hidden & (1u << row)) != 0) into.Hidden |= 1u << place;
                var at = equipment.Slice(Start + row * Stride, Stride);
                var entity = new EntityId(ReadUInt32LittleEndian(at[Entity..]));
                into.Rows[place] = new(ReadUInt32LittleEndian(at[Item..]), entity.IsPlayer ? default : entity, null);
            }
        }
    }

    private const string ServerSlot = "ServerSlotAttachment", ClientSlot = "SlotAttachment";
    // The wing is the only thing worn that moves by its player's animation state and is listed as worn equipment.
    private static readonly string[] ClientWing = ["VisualEquipment", "CopyParentAnimationGraphState", ClientSlot];

    private sealed record Wing(ConcurrentEntity Ref, uint Item);
    private readonly Dictionary<EntityId, Wing> _wings = [];
    private Layout? _layout;
    private int? _slotAt;
    private byte[] _bytes = [];
    private ulong _owner;
    private ulong _wingSession;
    private long _searchedAt;
    private readonly Dictionary<EntityId, int> _missed = [];  // walks in a player's glide that found no wing
    private ConcurrentEntity[] _found = new ConcurrentEntity[64];

    private static bool Joined => Client.Available && Client.IsClient && !Client.IsHosting;

    internal void Reset()
    {
        _wings.Clear();
        _layout = null;
        _slotAt = null;
        _wingSession = 0;
        _searchedAt = 0;
        _missed.Clear();
    }

    public ulong Session => Joined ? Client.InGame ? Client.ClientWorldSession : 0
        : World.Available ? 1ul << 32 | (Client.Available ? Client.ServerWorldSession : 1) : 0;

    public void Players(List<EntityId> into)
    {
        if (!Joined)
        {
            if (!Kiln.Players.Available) return;
            foreach (var player in Kiln.Players.All)
                if (player.InGame) into.Add(player.Entity);
            return;
        }
        var local = Client.LocalPlayer;
        if (!local.IsNone) into.Add(local);
        if (!Client.TryGetOtherPlayers(out var others)) return;
        foreach (var other in others)
            if (other.IsLoaded && other.Entity != local) into.Add(other.Entity);
    }

    public VisualOverride? Effective(EntityId player, VisualSlot slot) => Visuals.Effective(player, slot);

    private ulong Owner => _owner != 0 ? _owner : _owner = Backend.Current.OwnerCreate("kiln.visuals.seen");

    public bool Read(EntityId player, bool gear, bool wing, SeenFacts into)
    {
        if (!GameTypes.Available || Owner == 0) return false;
        var joined = Joined;
        var kind = joined ? WorldKind.Client : WorldKind.Server;
        var body = WorldConcurrent.OpenForService(_owner, player, kind);
        if (!body.IsOk) return false;
        into.Invisible = PlayerStates.Check(player, PlayerStateId.Invisible) == true;
        if (gear)
        {
            if ((_layout ??= Layout.Resolve()) is not { } layout) return false;
            if (_bytes.Length != layout.Size) _bytes = new byte[layout.Size];
            var copy = WorldConcurrent.ReadBytesForService(_owner, body.Value, "Equipment", _bytes);
            if (copy.Status != ReadStatus.Ok || copy.Written != layout.Size) return false;
            layout.Fill(_bytes, into);
            into.Shown = PlayerStates.GearVisibilityOf(player)?.Shown ?? PlayerGearSlots.All;
            // Another player's armour slots don't reach a joined client. The rows say what it draws of them.
            var worn = PlayerStates.EquipmentOf(player);
            var whole = worn != null && (!joined || player == Client.LocalPlayer);
            for (var i = 0; worn != null && i < into.Worn.Length; i++)
            {
                var piece = worn[(PlayerEquipSlot)i].Id;
                if (piece == 0) piece = worn[(PlayerEquipSlot)(i + into.Worn.Length)].Id;
                into.Worn[i] = piece != 0 || whole ? piece : null;
            }
            for (var place = 0; place < into.Rows.Length; place++)
                if (into.Rows[place] is { Entity.IsNone: false } row) into.Rows[place] = row with { Hangs = HangsOn(row.Entity, kind) };
        }
        if (wing) ReadWing(player, joined, into);
        return true;
    }

    private Slot? HangsOn(EntityId entity, WorldKind kind)
    {
        // A pair of daggers has none: the pair's own entity hangs nowhere, its two blades do.
        _slotAt ??= GameTypes.Find("keen::ecs::SlotAttachment")?.Field("attachmentSlot") is { Type.Size: 1 } f ? f.Offset : -1;
        if (_slotAt is not (>= 0 and < 256) ||
            WorldConcurrent.OpenForService(_owner, entity, kind) is not { IsOk: true } open) return null;
        Span<byte> bytes = stackalloc byte[256];
        var copy = WorldConcurrent.ReadBytesForService(_owner, open.Value, ClientSlot, bytes);
        return copy.Status == ReadStatus.Ok && copy.Written > _slotAt && VfxSlots.TryKiln(bytes[_slotAt.Value], out var slot) ? slot : null;
    }

    private void ReadWing(EntityId player, bool joined, SeenFacts into)
    {
        var session = Session;
        if (_wingSession != session)
        {
            _wings.Clear();
            _missed.Clear();
            _wingSession = session;
        }
        if (!StillThere(player, joined))
        {
            _wings.Remove(player);
            var gliding = PlayerStates.Check(player, PlayerStateId.HangGliding);
            if (gliding == false)
            {
                _missed.Remove(player);
                into.WingKnown = true;
                return;
            }
            // A glide without a wing, and a player whose state isn't known here, are looked at twice a second.
            var missed = _missed.GetValueOrDefault(player);
            if (!Search(joined, gliding == null || missed >= 8 ? 500 : 60)) return;
            if (_wings.ContainsKey(player)) _missed.Remove(player);
            else _missed[player] = Math.Min(missed + 1, 8);
        }
        into.WingKnown = true;
        if (_wings.TryGetValue(player, out var wing)) into.Wing = new(wing.Item, wing.Ref.Id, null);
    }

    private bool StillThere(EntityId player, bool joined)
    {
        if (!_wings.TryGetValue(player, out var wing)) return false;
        var now = WorldConcurrent.OpenForService(_owner, wing.Ref.Id, joined ? WorldKind.Client : WorldKind.Server);
        return now.IsOk && now.Value.Generation == wing.Ref.Generation;
    }

    // One walk through the entities finds the wings of everybody. A wing comes 0.15 s into a glide, so a few walks per glide at
    // most, and never two within that many ms. False: the walk isn't possible here.
    private bool Search(bool joined, int apart)
    {
        var now = Environment.TickCount64;
        if (now - _searchedAt < apart) return true;
        _searchedAt = now;
        if (!joined)
        {
            if (!Capabilities.Is(EntitySet.Capability) || !Spawn.Available) return false;
            foreach (var entity in World.Query(ServerSlot))
                if (Spawn.Inspect(entity) is { Parent.IsPlayer: true, Template: { } template } info &&
                    WingItem(info.Parent, template) is { } item && WorldConcurrent.OpenForService(_owner, entity) is { IsOk: true } open)
                    _wings[info.Parent] = new(open.Value, item);
            return true;
        }
        var query = new EntityQuery(WorldKind.Client, ClientWing);
        var result = WorldConcurrent.QueryForService(_owner, query, _found);
        if (result.Status == ReadStatus.TooSmall)
        {
            _found = new ConcurrentEntity[result.Required + 16];
            result = WorldConcurrent.QueryForService(_owner, query, _found);
        }
        if (result.Status != ReadStatus.Ok) return result.Status == ReadStatus.Changed;
        for (var i = 0; i < result.Count; i++)
        {
            var entity = _found[i];
            // In the client's world the number beside the id is the entity's parent (body_places.cpp, move_wing).
            var parent = new EntityId(entity.Generation);
            if (!parent.IsPlayer) continue;
            var template = WorldConcurrent.TemplateForService(_owner, entity);
            _wings[parent] = new(entity, template.IsOk ? WingItem(parent, template.Value) ?? 0 : 0);
        }
        return true;
    }

    // The item whose wing it is: the shown one, the worn one, else any glider that has this wing.
    private static uint? WingItem(EntityId player, Guid template)
    {
        if (Visuals.Effective(player, VisualSlot.Glider)?.Item is { } look && PlayerModels.WingOf(look) == template) return look.Value;
        var worn = PlayerStates.EquipmentOf(player)?[PlayerEquipSlot.Glider].Id ?? 0;
        if (worn != 0 && PlayerModels.WingOf(new ItemId(worn)) == template) return worn;
        return PlayerModels.GliderOf(template) is { IsNone: false } item ? item.Value : null;
    }
}
