// SPDX-License-Identifier: MIT
// GameInput.Ammo, play.Ammo and play.SelectAmmoItem(ItemId) (since 0.2.0-dev.33.23, mod API 0.2.71; the owner's ask of 12-20:
// "if I can grab the ammo at this index, and maybe iterate through and see what ammo the player has"). Every "do" gets a
// "get": GameInputPlayer.SelectAmmo(i) picks place i of the list the game shows for the item in hand, and this reads that
// list, so that list[i] is what SelectAmmo(i) picks. Native: kiln.ui.ammo v2's list (kiln_ui_ammo.h), owned copies of the
// HUD's first selector state as each full build leaves it, the state the game's selection input reads
// (docs/re/game-input.md "The ammunition's list"). Here because kiln.ui.ammo is Kiln.Ui's binding and AmmoKinds (Kiln.Items)
// and GameInputPlayer (Kiln.Client) are both visible here; the members are C# extensions on GameInput and GameInputPlayer.
using System.Collections;

namespace Kiln;

/// <summary>One row of a <see cref="PlayerAmmo"/> list: the item at a place and the count the game shows next to it.
/// Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
/// <param name="Index">Its place in the list: what <c>play.SelectAmmo(Index)</c> picks.</param>
/// <param name="Item">The item (the arrow, the spell, the bait, the material).</param>
/// <param name="Count">The count the game shows (its stock, a picture: not inventory authority).</param>
public readonly record struct AmmoEntry(int Index, ItemId Item, int Count)
{
    /// <summary>The item's name for players (<c>Items.DisplayName</c>'s chain; never null or empty). Any thread.</summary>
    public string DisplayName => ItemNames.Of(Item).Name;

    /// <summary>The entry in one line, for a log.</summary>
    public override string ToString() => $"[{Index}] {DisplayName} x{Count}";
}

/// <summary>The list of ammunition the game shows for the local player's item in hand, in the game's own order: the
/// arrows for a bow, the spells for a staff or wand, the bait for a fishing rod, the materials for a building item. Entry
/// <c>[i]</c> is what <see cref="GameInputPlayer.SelectAmmo(int)"/> with <c>i</c> picks; <see cref="Selected"/> is the row
/// the game marks chosen. Read it with <c>GameInput.Ammo</c>, <c>play.Ammo</c> or <c>GameInput.AmmoOf(kind)</c>.
/// An immutable copy of one frame. Client only. Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
/// <remarks>
/// <para>The order is the player's sort of the list (the game's sort button: where the items lie, last used, amount,
/// curated, favourites), so an item's place can change: after a pick (last used), when a count changes (amount), when a
/// stack moves. Find an item with <see cref="IndexOf"/>, or pick it with <c>play.SelectAmmoItem(item)</c>, rather than keeping
/// a place. Mod rows of <c>Ui.AmmoList.Provide</c> are in it as the HUD shows them.</para>
/// <para>The game builds the list again every frame; Kiln copies it after each build. <see cref="Revision"/> changes when
/// anything in any list, the item in hand or the session changes, and the read returns the same object until it does, so
/// reading it every frame costs a short native copy and no allocation.</para>
/// </remarks>
[ClientOnly]
public sealed class PlayerAmmo : IReadOnlyList<AmmoEntry>
{
    private readonly AmmoEntry[] _entries;

    internal static readonly PlayerAmmo Unknown = new(AmmoKinds.None, default, [], -1, false, 0, false);

    internal PlayerAmmo(AmmoKinds kind, ItemId held, AmmoEntry[] entries, int selected, bool truncated, ulong revision, bool known)
    {
        Kind = kind;
        Held = held;
        _entries = entries;
        SelectedIndex = selected >= 0 && selected < entries.Length ? selected : -1;
        Truncated = truncated;
        Revision = revision;
        Known = known;
    }

    /// <summary>False when Kiln has no list to give: the row <c>ui.ammo.list</c> is off (a dedicated server, an unmeasured
    /// game build; <c>Capabilities.Why("ui.ammo.list")</c>), or the game has not built one yet in this world. The list is
    /// empty then and <see cref="Kind"/> is <see cref="AmmoKinds.None"/>.</summary>
    public bool Known { get; }

    /// <summary>Which list: one of <see cref="AmmoKinds"/>; <see cref="AmmoKinds.None"/> when the item in hand takes no
    /// list (a sword, empty hands) or the list is not <see cref="Known"/>.</summary>
    public AmmoKinds Kind { get; }

    /// <summary>The item in hand the list was built for (the bow, the staff); default when the hand is empty or not
    /// known.</summary>
    public ItemId Held { get; }

    /// <summary>The place of the row the game marks chosen, -1 for none: the item the weapon uses (the arrow on the
    /// string, the spell the staff casts), or the one just picked while the game waits for its server's answer.</summary>
    public int SelectedIndex { get; }

    /// <summary>The row the game marks chosen (<see cref="SelectedIndex"/>); null for none.</summary>
    public AmmoEntry? Selected => SelectedIndex >= 0 ? _entries[SelectedIndex] : null;

    /// <summary>The game lists more rows than the 128 here (every place <see cref="GameInputPlayer.SelectAmmo(int)"/>
    /// reaches is here).</summary>
    public bool Truncated { get; }

    /// <summary>Changes whenever any list, the item in hand or the session changes; 0 when not <see cref="Known"/>.
    /// Compare it with the last one you saw to know that something changed.</summary>
    public ulong Revision { get; }

    /// <summary>The number of rows.</summary>
    public int Count => _entries.Length;

    /// <summary>The row at a place: what <c>play.SelectAmmo(index)</c> picks.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is outside 0..<see cref="Count"/>-1.</exception>
    public AmmoEntry this[int index] => (uint)index < (uint)_entries.Length ? _entries[index]
        : throw new ArgumentOutOfRangeException(nameof(index), index, $"the list has {_entries.Length} rows");

    /// <summary>The place of <paramref name="item"/>'s row, or -1 when the list does not have it.</summary>
    public int IndexOf(ItemId item)
    {
        if (item.IsNone) return -1;
        for (var i = 0; i < _entries.Length; i++)
            if (_entries[i].Item == item) return i;
        return -1;
    }

    /// <summary>Whether the list has a row of <paramref name="item"/>.</summary>
    public bool Contains(ItemId item) => IndexOf(item) >= 0;

    /// <inheritdoc/>
    public IEnumerator<AmmoEntry> GetEnumerator() => ((IEnumerable<AmmoEntry>)_entries).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The list in one line, for a log.</summary>
    public override string ToString() => !Known ? "ammo: not known" : Kind == AmmoKinds.None ? "ammo: none for the item in hand"
        : $"ammo {Kind}: {Count} rows, selected {SelectedIndex}" + (Truncated ? " (more than 128)" : "");
}

/// <summary>The ammunition list's reads and the pick by item: <c>GameInput.Ammo</c>, <c>GameInput.AmmoOf(kind)</c>,
/// <c>play.Ammo</c> and <c>play.SelectAmmoItem(item)</c>. Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
public static unsafe class GameInputAmmo
{
    extension(GameInput)
    {
        /// <summary>The list the game shows for the local player's item in hand, in its own order: entry <c>[i]</c> is what
        /// <see cref="GameInputPlayer.SelectAmmo(int)"/> with <c>i</c> picks (<see cref="PlayerAmmo"/>).</summary>
        /// <remarks>Any thread; never throws. Empty and not <see cref="PlayerAmmo.Known"/> where Kiln cannot read it (a
        /// server, an unmeasured build); <see cref="AmmoKinds.None"/> when the item in hand takes no list. Also on a game
        /// that joined a server without Kiln: the list is the game's own, read on this game.</remarks>
        /// <example><code>
        /// var ammo = GameInput.Ammo;
        /// if (ammo.Selected is { } arrow) Log.Info($"nocked: {arrow.DisplayName} x{arrow.Count}");
        /// foreach (var a in ammo) Log.Info(a.ToString());
        /// </code></example>
        [ClientOnly, AnyThread]
        public static PlayerAmmo Ammo => Read(UiAmmoNative.StockActive);

        /// <summary>One list by its kind, whatever is in hand (the arrows while the player holds a staff): as the game
        /// last built it. Only the list of the item in hand is the one <see cref="GameInputPlayer.SelectAmmo(int)"/>
        /// picks from.</summary>
        /// <param name="kind">One kind (a single flag of <see cref="AmmoKinds"/>, not <see cref="AmmoKinds.None"/>).</param>
        /// <returns>The list; empty and not <see cref="PlayerAmmo.Known"/> where Kiln cannot read it.</returns>
        /// <exception cref="ArgumentException"><paramref name="kind"/> is not exactly one kind.</exception>
        [ClientOnly, AnyThread]
        public static PlayerAmmo AmmoOf(AmmoKinds kind) => Read(StockOf(kind) ??
            throw new ArgumentException("one kind: Arrow, Spell, FishingBait, TerrainMaterial, BuildingMaterial, RoofMaterial or OvergrowthMaterial", nameof(kind)));
    }

    extension(GameInputPlayer play)
    {
        /// <summary>The list <see cref="GameInputPlayer.SelectAmmo(int)"/> picks from: <c>GameInput.Ammo</c> (the local
        /// player's, which every <see cref="GameInputPlayer"/> plays).</summary>
        [ClientOnly, AnyThread]
        public PlayerAmmo Ammo => Read(UiAmmoNative.StockActive);

        /// <summary>Chooses <paramref name="item"/> in the list the game shows for the item in hand: its place in
        /// <c>play.Ammo</c> now, as <see cref="GameInputPlayer.SelectAmmo(int)"/> picks it. Since 0.2.0-dev.33.23 (mod API
        /// 0.2.71); a name of its own beside <c>SelectAmmo(int)</c>, so <c>play.SelectAmmo(default)</c> and
        /// <c>var pick = play.SelectAmmo;</c> keep their meaning.</summary>
        /// <remarks>The place is found when this is called and the game takes it at the next input sample. The list is
        /// built again every frame, so in that frame it can change under the place: rarely, when the list is sorted by
        /// last use or amount and the player picks or a count changes in the same frame, or when the item in hand changes
        /// in that frame (the game then takes the place in the new item's list). Check <c>play.Ammo.Selected</c>
        /// afterwards when that matters. An item the list does not have answers
        /// <see cref="GameInputRefusal.NotListed"/> at once and sends nothing; a build without the list's read
        /// (<c>ui.ammo.list</c> off) or without the input answers <see cref="GameInputRefusal.Unsupported"/>. Otherwise as
        /// <see cref="GameInputPlayer.SelectAmmo(int)"/>.</remarks>
        /// <param name="item">The item to choose.</param>
        /// <returns>The step's answer.</returns>
        /// <exception cref="ObjectDisposedException">The player is disposed.</exception>
        /// <exception cref="InvalidOperationException">16 unfinished steps already.</exception>
        /// <example><code>
        /// var fire = new ItemId(0x1234abcd);  // the fire spell
        /// var r = await play.SelectAmmoItem(fire);
        /// if (r.Refusal == GameInputRefusal.NotListed) Log.Info("the player carries no fire spell for this staff");
        /// </code></example>
        [ClientOnly, AnyThread]
        public Task<GameInputResult> SelectAmmoItem(ItemId item)
        {
            ArgumentNullException.ThrowIfNull(play);
            ObjectDisposedException.ThrowIf(play.Core.Ended, play);
            var list = Read(UiAmmoNative.StockActive);
            if (!list.Known) return Task.FromResult(UiAmmoNative.ListFn == null || !Capabilities.Is(Ui.AmmoList.ListCapability)
                ? GameInputResult.Unknown : GameInputResult.NotListed);
            var at = list.IndexOf(item);
            return at < 0 ? Task.FromResult(GameInputResult.NotListed) : play.SelectAmmo(at);
        }
    }

    // kiln-game-value: not a game value: Kiln's own C ABI (kiln_ui_ammo.h KUA_STOCK_*) to AmmoKinds, both Kiln's
    internal static AmmoKinds KindOf(uint stock) => stock switch
    {
        UiAmmoNative.StockArrow => AmmoKinds.Arrow,
        UiAmmoNative.StockSpell => AmmoKinds.Spell,
        UiAmmoNative.StockTerrain => AmmoKinds.TerrainMaterial,
        UiAmmoNative.StockBlueprint => AmmoKinds.BuildingMaterial,
        UiAmmoNative.StockRoof => AmmoKinds.RoofMaterial,
        UiAmmoNative.StockOvergrowth => AmmoKinds.OvergrowthMaterial,
        UiAmmoNative.StockBait => AmmoKinds.FishingBait,
        _ => AmmoKinds.None,
    };

    internal static uint? StockOf(AmmoKinds kind) => kind switch
    {
        AmmoKinds.Arrow => UiAmmoNative.StockArrow,
        AmmoKinds.Spell => UiAmmoNative.StockSpell,
        AmmoKinds.TerrainMaterial => UiAmmoNative.StockTerrain,
        AmmoKinds.BuildingMaterial => UiAmmoNative.StockBlueprint,
        AmmoKinds.RoofMaterial => UiAmmoNative.StockRoof,
        AmmoKinds.OvergrowthMaterial => UiAmmoNative.StockOvergrowth,
        AmmoKinds.FishingBait => UiAmmoNative.StockBait,
        _ => null,
    };

    // The last list read per asked stock (0..6, 7 the item in hand's): returned again while the revision stands.
    private static readonly PlayerAmmo?[] Cache = new PlayerAmmo?[UiAmmoNative.StockCount + 1];

    /// <summary>One list (<see cref="UiAmmoNative.StockActive"/> or a stock). Any thread; never throws.</summary>
    internal static PlayerAmmo Read(uint stock)
    {
        try
        {
            var fn = UiAmmoNative.ListFn;
            if (fn == null || !Capabilities.Is(Ui.AmmoList.ListCapability)) return PlayerAmmo.Unknown;
            var slot = stock == UiAmmoNative.StockActive ? (int)UiAmmoNative.StockCount : (int)stock;
            UiAmmoNative.List head = default;
            head.Size = UiAmmoNative.ListHeadSize;
            var rc = fn(stock, &head);
            if (rc != UiAmmoNative.Ok || head.Revision == 0) return PlayerAmmo.Unknown;
            if (Volatile.Read(ref Cache[slot]) is { } kept && kept.Revision == head.Revision) return kept;
            UiAmmoNative.List full = default;
            full.Size = (uint)sizeof(UiAmmoNative.List);
            rc = fn(stock, &full);
            if (rc != UiAmmoNative.Ok || full.Revision == 0) return PlayerAmmo.Unknown;
            var n = (int)Math.Min(full.Count, (uint)UiAmmoNative.ListCapacity);
            var entries = new AmmoEntry[n];
            for (var i = 0; i < n; i++)
                entries[i] = new AmmoEntry(i, new ItemId(full.Rows[i].Item), (int)Math.Min(full.Rows[i].Count, int.MaxValue));
            var list = new PlayerAmmo(KindOf(full.Stock), new ItemId(full.HeldItem), entries, full.Valid != 0 ? (int)full.Selected : -1,
                full.Total > full.Count, full.Revision, true);
            Volatile.Write(ref Cache[slot], list);
            return list;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return PlayerAmmo.Unknown;
        }
    }

    /// <summary>Test hook.</summary>
    internal static void ResetForTests() => Array.Clear(Cache);
}
