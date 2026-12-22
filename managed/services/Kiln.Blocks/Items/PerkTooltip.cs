// SPDX-License-Identifier: MIT
// The game's stock enhancement rows use the type's ItemInfo. On a Kiln client whose build has the perk walks measured
// (ui.tooltip.perks: Kiln.Ui's perks provider), the proven copy's rows read its own perks instead: every override whose perk
// resolves (and "none", no row) goes to the game's rows, and its "This item · Perk N ..." line goes. The lines stay where the
// rows did not show the copy's perk: an unqualified build or an older core (the row is off), a copy the UI has not proven,
// an override the catalog cannot resolve yet, a slot past the record's available count. A slot whose override names the
// very perk the type already has there adds nothing: the game's own row shows it, so no line is made and the rows are left
// alone (compared by perk id; a type that cannot be read keeps the line). No item definition, slot count, unlock state or
// other item's presentation is changed here.
namespace Kiln;

internal static partial class PerkKeepRuntime
{
    /// <summary>Starts listening to the keeper's existing kiln:instance key. No slot capture or
    /// tooltip hook until the first actual override arrives. Called once on the client tick.</summary>
    static partial void StartTooltip()
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            var client = new PerkTooltipClient(Key, InstanceData.Synced, ResolveTooltipName, ResolveTooltipId, ReadTypePerks,
                UiTooltipNative.PerksShown);
            Events.On<InstanceDataSyncedEvent>(client.Changed);
            Events.On<ContentReadyEvent>(_ => client.Invalidate());
            Events.On<ContentChangedEvent>(e => { if (e.Kind is null) client.Invalidate(); });
            Ui.Screens.Changed += (_, _) => client.Invalidate();
            ServiceTickAccess.Add("kiln item perk tooltips",
                _ => client.Tick(InstanceData.Synced, Ui.Tooltip.AddInstanceLines, UiTooltipNative.RegisterPerks));
        }
        catch (Exception e)
        {
            // Never disable the gear keeper or its server tick if the optional client UI is missing.
            Backend.Current.Log(0, LogLevel.Warn, $"kiln item perk tooltip unavailable: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    /// <summary>Resolve both vanilla perks and synced PerkBlock definitions on the tick thread.</summary>
    private static string? ResolveTooltipName(string name)
    {
        try
        {
            return PerkNames.TryResolve(name, out var id, out var text) && id != 0 ? text : null;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            return null; // the catalog can still be loading
        }
    }

    /// <summary>The perk id of a saved override name; null while the catalog cannot resolve it.</summary>
    private static uint? ResolveTooltipId(string name)
    {
        try
        {
            return PerkNames.TryResolve(name, out var id, out _) && id != 0 ? id : null;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            return null; // the catalog can still be loading
        }
    }

    /// <summary>The perk ids of the item type's five slots as the game's own enhancement rows show them
    /// (ItemInfo.perkIds; 0 = no perk). Null when the type cannot be read; a slot the build lacks is null.</summary>
    private static uint?[]? ReadTypePerks(uint item)
    {
        try
        {
            if (Content.ItemData.Get(item) is not { } data) return null;
            var perks = new uint?[Items.MaxEnhancements];
            for (var i = 0; i < perks.Length; i++)
            {
                try { perks[i] = unchecked((uint)data.Get($"perkIds[{i}]").Integer); }
                catch (Exception e) when (e is KeyNotFoundException or ArgumentException) { } // no such slot here: unknown
            }
            return perks;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            return null; // kiln.gamedata can still be loading
        }
    }
}

/// <summary>Publishes immutable lines from the tick to a client renderer. SyncedItem is a snapshot:
/// the UI also checks the current value so removal wins even before the host delivers its next tick.</summary>
/// <param name="overrideId">A saved override name's perk id, or null when it cannot be resolved (now).</param>
/// <param name="typePerks">The item type's five perk ids (0 = empty slot, null entry = slot unreadable), or null when the
/// whole type cannot be read. Both are optional: without them every override keeps its line.</param>
/// <param name="shown">Inside the lines provider: the slots whose rows the game read from the shown copy's perks in this
/// item detail occurrence (bit i = slot i; Kiln.Ui's PerksShown). Their lines go; without it every line stays.</param>
internal sealed class PerkTooltipClient(InstanceKey<PerkKeptData> key, Func<EntityId, SyncedItem?> find,
    Func<string, string?> displayName, Func<string, uint?>? overrideId = null, Func<uint, uint?[]?>? typePerks = null,
    Func<uint>? shown = null, Func<PerkValues.Roll, (uint? Id, string? Title)>? readValue = null)
{
    private const uint AllSlots = (1u << Items.MaxEnhancements) - 1;

    /// <summary>One copy: its lines (line i for slot <paramref name="slots"/>[i]) and the slots the game's rows can show from
    /// it (<paramref name="rowMask"/>; <paramref name="rowPerks"/> their perk ids, 0 = no perk).</summary>
    private sealed class Entry(SyncedItem snapshot, TooltipLine[] lines, int[] slots, uint rowMask, uint[] rowPerks)
    {
        private readonly UiTooltipLines?[] _byShown = new UiTooltipLines?[AllSlots + 1];

        public SyncedItem Snapshot => snapshot;
        public uint RowMask => rowMask;
        public uint[] RowPerks => rowPerks;

        /// <summary>The lines left when the rows showed the slots in <paramref name="shownSlots"/> from this copy (a line
        /// would repeat its row). Made once per mask: the provider runs in every frame the detail view is open.</summary>
        public UiTooltipLines For(uint shownSlots)
        {
            shownSlots &= rowMask;
            if (_byShown[shownSlots] is { } made) return made;
            var keep = new List<TooltipLine>(lines.Length);
            for (var i = 0; i < lines.Length; i++)
                if (((shownSlots >> slots[i]) & 1) == 0) keep.Add(lines[i]);
            made = keep.Count == 0 ? UiTooltipLines.None : new UiTooltipLines(true, null, keep.ToArray());
            return _byShown[shownSlots] = made;
        }
    }

    private volatile Dictionary<EntityId, Entry> _entries = [];
    private UiValueRegistration? _registration;
    private UiValueRegistration? _perks;
    private int _dirty = 1;
    private int _retryValues;

    /// <summary>Resolve after sync, content reload or reopening a screen. The host may be on a different thread.</summary>
    internal void Invalidate() => Interlocked.Exchange(ref _dirty, 1);

    /// <summary>The channel reports moves, disconnects, destruction and restoration as well as edits.</summary>
    internal void Changed(InstanceDataSyncedEvent e)
    {
        // Every change replaces the item's immutable snapshot, including changes to other keys.
        if ((e.Mod == key.Mod && e.Key == key.Name) || _entries.ContainsKey(e.Item.Entity)) Invalidate();
    }

    /// <summary>Coalesce all changes in one server message and bind the providers only when needed.</summary>
    internal void Tick(Func<IReadOnlyList<SyncedItem>> read,
        Func<UiTooltipLinesProvider, TooltipPlace, UiValueRegistration> register,
        Func<UiTooltipPerksProvider, UiValueRegistration>? registerPerks = null)
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0 && (_retryValues == 0 || --_retryValues != 0)) return;
        try
        {
            Refresh(read());
            Register(register, registerPerks); // The UI bridge checks the capability, refreshing stale service reports first.
        }
        catch (KilnUnavailableException)
        {
            Refresh([]); // Release old snapshots. A later screen, content or sync change retries.
        }
    }

    /// <summary>Use only instance providers. A type-only provider has no proof of which copy is shown. Each provider is
    /// optional for the other: where the perks row is off (an unqualified build, an older core) the lines say what differs,
    /// and where the lines cannot be bound (no Kiln window yet) the rows still show the copy's perks. Only when neither can
    /// be bound does the lines' <see cref="KilnUnavailableException"/> reach <see cref="Tick"/>, which lets the snapshots
    /// go.</summary>
    internal void Register(Func<UiTooltipLinesProvider, TooltipPlace, UiValueRegistration> register,
        Func<UiTooltipPerksProvider, UiValueRegistration>? registerPerks = null)
    {
        if (_entries.Count == 0) return;
        KilnUnavailableException? linesOff = null;
        if (_registration is null)
        {
            try
            {
                var result = register(Provide, TooltipPlace.AfterStats);
                if (result.Ok) _registration = result;
            }
            catch (KilnUnavailableException e)
            {
                linesOff = e; // the rows may still work: try them first; a later change asks for the lines again
            }
        }
        if (registerPerks is not null && _perks is null)
        {
            try
            {
                var result = registerPerks(ProvidePerks);
                if (result.Ok) _perks = result;
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
            {
                // the game's rows stay the type's; a later screen, content or sync change asks again
            }
        }
        if (linesOff is not null && _perks is null) throw linesOff;
    }

    /// <summary>Read only the keeper's typed value and verify both copies of the item type. Never
    /// intern network-supplied names. A missing local perk is labelled until content becomes ready.</summary>
    internal void Refresh(IReadOnlyList<SyncedItem> items)
    {
        var next = new Dictionary<EntityId, Entry>();
        var types = new Dictionary<uint, uint?[]?>(); // each type's slots are read once per refresh
        Dictionary<PerkValues.Roll, (uint? Id, string? Title)>? rolls = null;
        _retryValues = 0;
        foreach (var item in items)
        {
            if (item.Entity.IsNone || item.Item.IsNone) continue;
            PerkKeptData? data;
            try
            {
                if (!item.TryGet(key, out data)) continue;
            }
            catch (InvalidDataException) { continue; }
            if (data.Item != item.Item.Value || data.Slots is not { Length: Items.MaxEnhancements } slots ||
                slots.Any(s => s is not null && (string.IsNullOrWhiteSpace(s) || s.Any(char.IsControl)))) continue;
            var lines = new List<TooltipLine>(Items.MaxEnhancements);
            var lineSlots = new List<int>(Items.MaxEnhancements);
            uint rowMask = 0;
            var rowPerks = new uint[Items.MaxEnhancements];
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i] is not { } name) continue; // inherit the type
                var none = name.Equals("none", StringComparison.OrdinalIgnoreCase);
                uint? id;
                string? valueTitle = null;
                var value = PerkValues.Parse(name);
                if (value is { } roll)
                {
                    rolls ??= [];
                    if (!rolls.TryGetValue(roll, out var resolved))
                        rolls[roll] = resolved = (readValue ?? PerkValues.Tooltip)(roll);
                    (id, valueTitle) = resolved;
                    if (id == null) _retryValues = 25;
                }
                else id = none ? 0u : overrideId?.Invoke(name);
                // The game's own row for this slot already says it: no news. Anything unreadable keeps the line.
                if (typePerks is not null && TypePerkIn(types, typePerks, data.Item, i) is { } have && id == have) continue;
                if (id is { } perk)
                {
                    // the rows can show it (a resolved perk, or no row for "none"); the line is the fallback
                    rowMask |= 1u << i;
                    rowPerks[i] = perk;
                }
                lineSlots.Add(i);
                if (none)
                    lines.Add(new TooltipLine($"This item · Perk {i + 1} removed", TooltipColor.Muted));
                else
                {
                    var title = value == null ? displayName(name) : valueTitle;
                    if (string.IsNullOrWhiteSpace(title) || title.Any(char.IsControl) || System.Text.Encoding.UTF8.GetByteCount(title) > 4000)
                        title = "Unknown perk";
                    lines.Add(new TooltipLine($"This item · Perk {i + 1} replaced by {title}"));
                }
            }
            if (lines.Count > 0) next[item.Entity] = new(item, lines.ToArray(), lineSlots.ToArray(), rowMask, rowPerks);
        }
        _entries = next;
        // Drop the instance providers when the last override goes away, including on disconnect.
        // A later connection must earn its own registration by supplying real overrides again.
        if (next.Count == 0)
        {
            var previous = _registration;
            var perks = _perks;
            _registration = null;
            _perks = null;
            previous?.Dispose();
            perks?.Dispose();
        }
    }

    private static uint? TypePerkIn(Dictionary<uint, uint?[]?> cache, Func<uint, uint?[]?> read, uint type, int slot)
    {
        if (!cache.TryGetValue(type, out var perks)) cache[type] = perks = read(type);
        return perks is { Length: Items.MaxEnhancements } ? perks[slot] : null;
    }

    /// <summary>Only the exact entity of the local inventory or open container, proved by the UI.
    /// A recipe, a stale sync, a new screen's first frame or another copy of this type gets no lines.
    /// The slots whose rows already showed this copy's perk lose their line.</summary>
    internal UiTooltipLines Provide(in UiValueContext context, in UiItemView item)
    {
        if (!Proven(in item, out var entry)) return UiTooltipLines.None;
        return entry.For(entry.RowMask != 0 && shown is not null ? shown() : 0);
    }

    /// <summary>The game's own rows of the proven copy (the same proof as its lines): each slot whose override resolves
    /// shows the copy's perk. Any other item, copy or view keeps the slots it was given.</summary>
    internal bool ProvidePerks(in UiItemView item, ref uint mask, Span<uint> perks)
    {
        if (!Proven(in item, out var entry) || entry.RowMask == 0) return true;
        for (var i = 0; i < Items.MaxEnhancements && i < perks.Length; i++)
        {
            if (((entry.RowMask >> i) & 1) == 0) continue;
            mask |= 1u << i;
            perks[i] = entry.RowPerks[i];
        }
        return true;
    }

    private bool Proven(in UiItemView item, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Entry? entry)
    {
        entry = null;
        if ((item.Flags & UiValuesNative.ViewServerEntity) == 0 || item.ServerEntity.IsNone ||
            !_entries.TryGetValue(item.ServerEntity, out var found) || found.Snapshot.Item != item.Item)
            return false;
        try
        {
            if (ReferenceEquals(find(item.ServerEntity), found.Snapshot))
            {
                entry = found;
                return true;
            }
            // Even another key on this same item can replace its immutable snapshot without an
            // event for our key. Refresh next tick, never reuse a line on the replacement.
            Invalidate();
            return false;
        }
        catch (KilnUnavailableException) { return false; }
    }
}
