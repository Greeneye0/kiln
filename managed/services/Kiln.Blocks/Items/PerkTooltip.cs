// SPDX-License-Identifier: MIT
// The game's stock enhancement rows use the type's ItemInfo. On a Kiln client the existing instance
// tooltip supplies an explicit replacement for each overridden slot immediately after those stats.
// A slot whose override names the very perk the type already has there adds nothing: the game's own
// row shows it, so no line is made (compared by perk id; a type that cannot be read keeps the line).
// No item definition, slot count, unlock state or other item's presentation is changed here.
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
            var client = new PerkTooltipClient(Key, InstanceData.Synced, ResolveTooltipName, ResolveTooltipId, ReadTypePerks);
            Events.On<InstanceDataSyncedEvent>(client.Changed);
            Events.On<ContentReadyEvent>(_ => client.Invalidate());
            Events.On<ContentChangedEvent>(e => { if (e.Kind is null) client.Invalidate(); });
            Ui.Screens.Changed += (_, _) => client.Invalidate();
            ServiceTickAccess.Add("kiln item perk tooltips", _ => client.Tick(InstanceData.Synced, Ui.Tooltip.AddInstanceLines));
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
internal sealed class PerkTooltipClient(InstanceKey<PerkKeptData> key, Func<EntityId, SyncedItem?> find,
    Func<string, string?> displayName, Func<string, uint?>? overrideId = null, Func<uint, uint?[]?>? typePerks = null)
{
    private sealed record Entry(SyncedItem Snapshot, UiTooltipLines Lines);

    private volatile Dictionary<EntityId, Entry> _entries = [];
    private UiValueRegistration? _registration;
    private int _dirty = 1;

    /// <summary>Resolve after sync, content reload or reopening a screen. The host may be on a different thread.</summary>
    internal void Invalidate() => Interlocked.Exchange(ref _dirty, 1);

    /// <summary>The channel reports moves, disconnects, destruction and restoration as well as edits.</summary>
    internal void Changed(InstanceDataSyncedEvent e)
    {
        // Every change replaces the item's immutable snapshot, including changes to other keys.
        if ((e.Mod == key.Mod && e.Key == key.Name) || _entries.ContainsKey(e.Item.Entity)) Invalidate();
    }

    /// <summary>Coalesce all changes in one server message and bind the provider only when needed.</summary>
    internal void Tick(Func<IReadOnlyList<SyncedItem>> read,
        Func<UiTooltipLinesProvider, TooltipPlace, UiValueRegistration> register)
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0) return;
        try
        {
            Refresh(read());
            Register(register); // The UI bridge checks the capability, refreshing stale service reports first.
        }
        catch (KilnUnavailableException)
        {
            Refresh([]); // Release old snapshots. A later screen, content or sync change retries.
        }
    }

    /// <summary>Use only an instance provider. A type-only provider has no proof of which copy is shown.</summary>
    internal void Register(Func<UiTooltipLinesProvider, TooltipPlace, UiValueRegistration> register)
    {
        if (_entries.Count == 0 || _registration is not null) return;
        var result = register(Provide, TooltipPlace.AfterStats);
        if (result.Ok) _registration = result;
    }

    /// <summary>Read only the keeper's typed value and verify both copies of the item type. Never
    /// intern network-supplied names. A missing local perk is labelled until content becomes ready.</summary>
    internal void Refresh(IReadOnlyList<SyncedItem> items)
    {
        var next = new Dictionary<EntityId, Entry>();
        var types = new Dictionary<uint, uint?[]?>(); // each type's slots are read once per refresh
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
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i] is not { } name) continue; // inherit the type
                var none = name.Equals("none", StringComparison.OrdinalIgnoreCase);
                // The game's own row for this slot already says it: no news. Anything unreadable keeps the line.
                if (typePerks is not null && TypePerkIn(types, typePerks, data.Item, i) is { } have &&
                    (none ? 0u : overrideId?.Invoke(name)) == have) continue;
                if (none)
                    lines.Add(new TooltipLine($"This item · Perk {i + 1} removed", TooltipColor.Muted));
                else
                {
                    var title = displayName(name);
                    if (string.IsNullOrWhiteSpace(title) || title.Any(char.IsControl) || System.Text.Encoding.UTF8.GetByteCount(title) > 4000)
                        title = "Unknown perk";
                    lines.Add(new TooltipLine($"This item · Perk {i + 1} replaced by {title}"));
                }
            }
            if (lines.Count > 0) next[item.Entity] = new(item, new UiTooltipLines(true, null, lines.ToArray()));
        }
        _entries = next;
        // Drop the instance provider when the last override goes away, including on disconnect.
        // A later connection must earn its own registration by supplying real overrides again.
        if (next.Count == 0)
        {
            var previous = _registration;
            _registration = null;
            previous?.Dispose();
        }
    }

    private static uint? TypePerkIn(Dictionary<uint, uint?[]?> cache, Func<uint, uint?[]?> read, uint type, int slot)
    {
        if (!cache.TryGetValue(type, out var perks)) cache[type] = perks = read(type);
        return perks is { Length: Items.MaxEnhancements } ? perks[slot] : null;
    }

    /// <summary>Only the exact entity of the local inventory or open container, proved by the UI.
    /// A recipe, a stale sync, a new screen's first frame or another copy of this type gets no lines.</summary>
    internal UiTooltipLines Provide(in UiValueContext context, in UiItemView item)
    {
        if ((item.Flags & UiValuesNative.ViewServerEntity) == 0 || item.ServerEntity.IsNone ||
            !_entries.TryGetValue(item.ServerEntity, out var entry) || entry.Snapshot.Item != item.Item)
            return UiTooltipLines.None;
        try
        {
            if (ReferenceEquals(find(item.ServerEntity), entry.Snapshot)) return entry.Lines;
            // Even another key on this same item can replace its immutable snapshot without an
            // event for our key. Refresh next tick, never reuse a line on the replacement.
            Invalidate();
            return UiTooltipLines.None;
        }
        catch (KilnUnavailableException) { return UiTooltipLines.None; }
    }
}
