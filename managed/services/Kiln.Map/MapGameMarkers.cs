// SPDX-License-Identifier: MIT
// The game's own markers on its map (0.2.0-dev.32.13, lane gel-native-map): rules that hide a type, draw it with another
// type's icon or show the markers the game hides, and the game's rows as it wrote them. Wraps kiln.markers.map v2
// (native/core/abi/services/kiln_markers_map.h, kiln-markers.dll). Guided by Worst Map (GreeneyeDS,
// worst-map-mod-enshrouded, MIT): its Map Key filters and its hidden-marker patch; Kiln's rules are the mechanism, the
// filter a player sees is a mod's. Nothing is saved and nothing changes in the world. Testable: MapGameMarkerCalls.
using System.Runtime.CompilerServices;
using System.Reflection;

namespace Kiln;

/// <summary>What a <see cref="MapGameMarkerRule"/> does. Since 0.2.0-dev.32.13.</summary>
public enum MapGameMarkerAction
{
    /// <summary>The type's markers are not drawn on the map.</summary>
    Hide = 1,

    /// <summary>The type's markers the game hides (<see cref="MapGameMarkerVisibility.Hidden"/>) are drawn too.</summary>
    Show = 2,

    /// <summary>The type's markers are drawn with another type's icon.</summary>
    Retype = 3,
}

/// <summary>The game's visibility of one of its map markers. Since 0.2.0-dev.32.13.</summary>
public enum MapGameMarkerVisibility
{
    /// <summary>Not drawn: the player has not found it yet.</summary>
    Hidden = 0,

    /// <summary>Drawn as a hint (the game's faded look).</summary>
    Hint = 1,

    /// <summary>Drawn.</summary>
    Visible = 2,

    /// <summary>Drawn as done (the game's completed look).</summary>
    Completed = 3,
}

/// <summary>A rule for one type of the game's own map markers: <see cref="Hide"/>, <see cref="Show"/> or
/// <see cref="Retype"/>. Rules match the type the game wrote, never one a rule gave. Since 0.2.0-dev.32.13.</summary>
public sealed record MapGameMarkerRule
{
    private MapGameMarkerRule(MapGameMarkerAction action, MarkerIcon type, MarkerIcon drawAs, MapGameMarkerVisibility showAs)
    {
        Action = action;
        Type = type;
        DrawAs = drawAs;
        ShowAs = showAs;
    }

    /// <summary>What it does.</summary>
    public MapGameMarkerAction Action { get; }

    /// <summary>The marker type it is for (the game's type id, as <see cref="Markers.Icons"/> lists them).</summary>
    public MarkerIcon Type { get; }

    /// <summary><see cref="MapGameMarkerAction.Retype"/>: the type whose icon is drawn; else <see cref="MarkerIcon.None"/>.</summary>
    public MarkerIcon DrawAs { get; }

    /// <summary><see cref="MapGameMarkerAction.Show"/>: the look a hidden marker is drawn with.</summary>
    public MapGameMarkerVisibility ShowAs { get; }

    /// <summary>The name of <see cref="Type"/> for players ("Well Plant"): the game's text where it has one, else made from
    /// its icon's name. Never null or empty.</summary>
    public string TypeDisplayName => MapGameMarkerCalls.TypeName(Type.Id).Name;

    /// <summary>The type's markers are not drawn on the map.</summary>
    /// <exception cref="ArgumentException"><paramref name="type"/> is <see cref="MarkerIcon.None"/>.</exception>
    public static MapGameMarkerRule Hide(MarkerIcon type) =>
        new(MapGameMarkerAction.Hide, CheckType(type, nameof(type)), MarkerIcon.None, MapGameMarkerVisibility.Hidden);

    /// <summary>The type's markers the game hides are drawn too, with <paramref name="showAs"/>'s look (it needs
    /// <see cref="MapGameMarkers.CanShowHidden"/>; without it the rule is kept but shows nothing). This shows the player
    /// what they have not found: a mod should do it only when its player asks.</summary>
    /// <exception cref="ArgumentException"><paramref name="type"/> is <see cref="MarkerIcon.None"/>, or
    /// <paramref name="showAs"/> is <see cref="MapGameMarkerVisibility.Hidden"/> or not a visibility.</exception>
    public static MapGameMarkerRule Show(MarkerIcon type, MapGameMarkerVisibility showAs = MapGameMarkerVisibility.Hint)
    {
        if (showAs is < MapGameMarkerVisibility.Hint or > MapGameMarkerVisibility.Completed)
            throw new ArgumentException("Hint, Visible or Completed", nameof(showAs));
        return new(MapGameMarkerAction.Show, CheckType(type, nameof(type)), MarkerIcon.None, showAs);
    }

    /// <summary>The type's markers are drawn with <paramref name="drawAs"/>'s icon (a type of <see cref="Markers.Icons"/>).</summary>
    /// <exception cref="ArgumentException"><paramref name="type"/> or <paramref name="drawAs"/> is
    /// <see cref="MarkerIcon.None"/>.</exception>
    public static MapGameMarkerRule Retype(MarkerIcon type, MarkerIcon drawAs) =>
        new(MapGameMarkerAction.Retype, CheckType(type, nameof(type)), CheckType(drawAs, nameof(drawAs)), MapGameMarkerVisibility.Hidden);

    private static MarkerIcon CheckType(MarkerIcon type, string name) =>
        type.Id != 0 ? type : throw new ArgumentException("a marker type (MarkerIcon.None is none)", name);

    /// <inheritdoc/>
    public override string ToString() => Action switch
    {
        MapGameMarkerAction.Hide => $"hide {TypeDisplayName}",
        MapGameMarkerAction.Show => $"show hidden {TypeDisplayName} as {ShowAs}",
        _ => $"draw {TypeDisplayName} as {MapGameMarkerCalls.TypeName(DrawAs.Id).Name}",
    };
}

/// <summary>One of the game's own markers on its map at the last client step, as the game wrote it, with what the rules
/// did to it. Since 0.2.0-dev.32.13.</summary>
/// <param name="Type">The type the game wrote.</param>
/// <param name="ShownAs">The type it is drawn as (<see cref="Type"/> unless <see cref="Retyped"/>;
/// <see cref="MarkerIcon.None"/> when <see cref="Removed"/>).</param>
/// <param name="Visibility">The game's visibility of it.</param>
/// <param name="Position">Where it is.</param>
/// <param name="LocaId">The game's text id of its name (0: none); <see cref="DisplayName"/> reads it.</param>
public sealed record MapGameMarkerRow(MarkerIcon Type, MarkerIcon ShownAs, MapGameMarkerVisibility Visibility,
    WorldPosition Position, uint LocaId)
{
    /// <summary>A rule took it off the map (<see cref="MapGameMarkerAction.Hide"/>, or a hidden marker no
    /// <see cref="MapGameMarkerAction.Show"/> rule keeps).</summary>
    public bool Removed { get; init; }

    /// <summary>A <see cref="MapGameMarkerAction.Retype"/> rule draws it as <see cref="ShownAs"/>.</summary>
    public bool Retyped { get; init; }

    /// <summary>A hidden marker a <see cref="MapGameMarkerAction.Show"/> rule draws.</summary>
    public bool ShownByRule { get; init; }

    /// <summary>Its name for players: the game's text of <see cref="LocaId"/>, else its type's
    /// (<see cref="TypeDisplayName"/>). Never null or empty.</summary>
    public string DisplayName => Name().Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => Name().Source;

    /// <summary>The name of its type ("Well Plant"): the game's text where it has one, else made from its icon's name.
    /// Never null or empty.</summary>
    public string TypeDisplayName => MapGameMarkerCalls.TypeName(Type.Id).Name;

    private (string Name, DisplayNameSource Source) Name() =>
        DisplayNames.GameText(LocaId) is { } own ? (own, DisplayNameSource.Game) : MapGameMarkerCalls.TypeName(Type.Id);
}

/// <summary>A game-map marker with its entity identity and a nonempty display name, from the same native snapshot.
/// A row without an entity (for example a player pin) has <see cref="EntityId.None"/>.</summary>
public sealed class MapGameMarkerDetail
{
    internal MapGameMarkerDetail(MapGameMarkerRow marker, EntityId entity, string? name)
    {
        Marker = marker;
        Entity = entity;
        DisplayName = string.IsNullOrWhiteSpace(name) ? $"Map marker {marker.Type.Id:x8}" : name;
    }

    /// <summary>The game's original row and any presentation rules applied to it.</summary>
    public MapGameMarkerRow Marker { get; }
    /// <summary>The associated entity, or <see cref="EntityId.None"/> when it has none.</summary>
    public EntityId Entity { get; }
    /// <summary>Never null or empty: localized game text, catalog name, then a derived readable name.</summary>
    public string DisplayName { get; }
}

/// <summary>The game's own markers on its world map, on this client: rules that hide a type, draw it with another type's
/// icon or show the markers the game hides, and the game's markers as it wrote them. The rules change only what the map
/// draws: nothing is saved and nothing changes in the world, and the game's own markers come back when the rules go (the
/// handle disposed, the mod unloaded). The compass, the world labels and the game's other marker lists are not changed.
/// Since 0.2.0-dev.32.13.</summary>
/// <remarks>
/// <para>Capabilities: <c>markers.game_rows</c> (<see cref="Available"/>: kiln-markers' map list and its step link) and
/// <c>markers.game_hidden</c> (<see cref="CanShowHidden"/>: the game's hidden-marker test on a measured game build).</para>
/// <para>Guided by Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT).</para>
/// </remarks>
[ClientOnly]
public static partial class MapGameMarkers
{
    /// <summary>The most rules one mod may set.</summary>
    public const int MaxRules = MapNative.MarkersRulesMax;

    /// <summary><see cref="Current"/> works here (capability <c>markers.game_rows</c>); the running build's visibility
    /// bytes are translated to <see cref="MapGameMarkerVisibility"/>. For writes, also check <see cref="RulesAvailable"/>.</summary>
    [AnyThread, CapabilityGuard("markers.game_rows")]
    public static bool Available => MapGameMarkerCalls.Can(MapGameMarkerCalls.RowsCap, out _);

    /// <summary>Nonempty <see cref="SetRules(MapGameMarkerRule[])"/> works here: the rows, their per-build visibility
    /// translation, the shared map-layer invalidation and owner-retirement callback are ready. Since 0.2.0-dev.32.13.</summary>
    [AnyThread, CapabilityGuard("markers.game_rows", "markers.game_rules")]
    public static bool RulesAvailable => Available && MapGameMarkerCalls.Can(MapGameMarkerCalls.RulesCap, out _);

    /// <summary>Why nonempty rules (including Retype) are refused here, or "" when available. Since 0.2.0-dev.32.13.</summary>
    [AnyThread]
    public static string RulesUnavailableReason => !MapGameMarkerCalls.Can(MapGameMarkerCalls.RowsCap, out var why)
        ? why : MapGameMarkerCalls.Can(MapGameMarkerCalls.RulesCap, out why) ? "" : why;

    /// <summary><see cref="MapGameMarkerAction.Show"/> rules draw the hidden markers here (capability
    /// <c>markers.game_hidden</c>).</summary>
    [AnyThread, CapabilityGuard("markers.game_rows", "markers.game_rules", "markers.game_hidden")]
    public static bool CanShowHidden => RulesAvailable && MapGameMarkerCalls.Can(MapGameMarkerCalls.HiddenCap, out _);

    /// <summary>Why the read-only rows are not available here ("" when they are).</summary>
    [AnyThread]
    public static string UnavailableReason => MapGameMarkerCalls.Can(MapGameMarkerCalls.RowsCap, out var why) ? "" : why;

    /// <summary>Sets this mod's rules (replacing its earlier ones; none: <see cref="ClearRules"/>), from the next client
    /// step until the handle is disposed or the mod unloads. For a type with rules of several mods, the newest mod's rule
    /// wins. Any thread.</summary>
    /// <param name="rules">At most <see cref="MaxRules"/>, one per type.</param>
    /// <returns>Dispose it to drop the rules (if they are still this mod's newest).</returns>
    /// <exception cref="ArgumentException">Null, more than <see cref="MaxRules"/>, two rules for one type, or a
    /// <see cref="MapGameMarkerAction.Retype"/> to a type the icon catalog does not have.</exception>
    /// <exception cref="KilnUnavailableException"><c>markers.game_rows</c> or <c>markers.game_rules</c> is off here
    /// (see <see cref="RulesUnavailableReason"/>); missing invalidation or translation never writes a guessed value.</exception>
    [AnyThread, RequiresCapability("markers.game_rows"), RequiresCapability("markers.game_rules")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose rules these are
    public static IDisposable SetRules(params MapGameMarkerRule[] rules) => Set(rules, Assembly.GetCallingAssembly());

    /// <inheritdoc cref="SetRules(MapGameMarkerRule[])"/>
    [AnyThread, RequiresCapability("markers.game_rows"), RequiresCapability("markers.game_rules")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose rules these are
    public static IDisposable SetRules(IEnumerable<MapGameMarkerRule> rules) => Set(rules, Assembly.GetCallingAssembly());

    private static IDisposable Set(IEnumerable<MapGameMarkerRule> rules, Assembly calling)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var list = rules.ToArray();
        if (list.Length > MaxRules) throw new ArgumentException($"at most {MaxRules} rules", nameof(rules));
        var seen = new HashSet<uint>();
        foreach (var r in list)
        {
            if (r is null) throw new ArgumentException("a rule is null", nameof(rules));
            if (!seen.Add(r.Type.Id)) throw new ArgumentException($"two rules for {r.TypeDisplayName} ({r.Type.Id:x8})", nameof(rules));
        }
        // a late call changes no rules; a live mod's own thread is that mod's, so its unload drops them
        var late = !ModContext.TryCallerOrRetired("MapGameMarkers.SetRules", calling, out var mod);
        return MapGameMarkerCalls.Set("MapGameMarkers.SetRules", list, mod, late);
    }

    /// <summary>Drops this mod's rules: the game's own markers come back at the next client step. Any thread.</summary>
    /// <exception cref="KilnUnavailableException"><c>markers.game_rows</c> is off here.</exception>
    [AnyThread, RequiresCapability("markers.game_rows")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose rules these are
    public static void ClearRules()
    {
        var late = !ModContext.TryCallerOrRetired("MapGameMarkers.ClearRules", Assembly.GetCallingAssembly(), out var mod);
        MapGameMarkerCalls.Set("MapGameMarkers.ClearRules", [], mod, late).Dispose();
    }

    /// <summary>The game's own markers on the map list at the last client step, as the game wrote them, with what the
    /// rules did (<see cref="MapGameMarkerRow.Removed"/>, ...). Kiln keeps them while a mod has rules or read them within
    /// the last 2 seconds: the first read starts it and may be empty, the next client step has them. Empty where
    /// <see cref="Available"/> is false. Any thread.</summary>
    [AnyThread]
    public static IReadOnlyList<MapGameMarkerRow> Current => MapGameMarkerCalls.Rows();

    /// <summary>The same native snapshot with entity identities and nonempty display names. Empty without
    /// <c>markers.game_identity</c> or on a native table older than v3. The first call starts the lazy snapshot.</summary>
    [AnyThread]
    public static IReadOnlyList<MapGameMarkerDetail> Details => MapGameMarkerCalls.Details();
}

internal static unsafe class MapGameMarkerCalls
{
    public const string RowsCap = "markers.game_rows", HiddenCap = "markers.game_hidden", RulesCap = "markers.game_rules";

    /// <summary>Tests: a capability's state (name -> on, why) instead of the registry's.</summary>
    internal static Func<string, (bool On, string Why)>? CapOverride;

    /// <summary>Tests: set_game_rules (owner, rules) -> rc and game_rows -> rows.</summary>
    internal static Func<ulong, MapNative.GameRule[], int>? SetOverride;
    internal static Func<MapNative.GameRow[]>? RowsOverride;

    private static readonly object Lock = new();
    private static readonly Dictionary<ulong, object> Newest = new();
    private static readonly HashSet<ModContext> Watched = new();
    private static ulong _owner;

    // the mod's unload: kiln-markers drops its rules with the owner, and the newest handle goes here
    private static void Retire(ModContext mod)
    {
        lock (Lock)
        {
            Watched.Remove(mod);
            if (mod.Owner != 0) Newest.Remove(mod.Owner);
        }
    }

    /// <summary>Tests: the newest handles held.</summary>
    internal static int HeldCount
    {
        get { lock (Lock) return Newest.Count; }
    }

    internal static (string Name, DisplayNameSource Source) TypeName(uint type) =>
        DisplayNames.Entry("mapMarkerLooks", $"game:marker_{type:x8}");

    internal static bool Can(string cap, out string why)
    {
        if (CapOverride is { } o)
        {
            (var on, why) = o(cap);
            return on;
        }
        if (!(MapRuntime.IsClientOverride?.Invoke() ?? (Client.Available && Client.IsClient)))
        {
            why = "the map's markers are a game client's";
            return false;
        }
        if (MapNative.M2 == null)
        {
            why = MapNative.Markers == null ? "kiln.markers.map is not here (no kiln-markers.dll)" : "this kiln-markers.dll's kiln.markers.map is older than v2 (0.2.0-dev.32.13)";
            return false;
        }
        if (Capabilities.Is(cap))
        {
            why = "";
            return true;
        }
        why = Capabilities.Why(cap) is { Length: > 0 } w ? w : $"{cap} is off";
        return false;
    }

    private static ulong Own()
    {
        if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.map");
        return _owner;
    }

    /// <summary>What a late call's rules answer: disposing it does nothing.</summary>
    private sealed class Nothing : IDisposable
    {
        internal static readonly Nothing Handle = new();

        public void Dispose() { }
    }

    internal static IDisposable Set(string api, MapGameMarkerRule[] rules, ModContext? mod, bool late)
    {
        lock (Lock)
        {
            if (!Can(RowsCap, out var why)) throw new KilnUnavailableException(RowsCap, why);
            if (rules.Length != 0 && !Can(RulesCap, out why)) throw new KilnUnavailableException(RulesCap, why);
            if (late) return Nothing.Handle;
            if (mod is { Alive: false })
            {
                // the retired instance's own call; a mod that went since its lookup, on a thread of its own, changes nothing
                if (ModContext.RunsHere(mod)) throw new KilnUnavailableException(RowsCap, "the mod is unloading");
                ModContext.LateCall(api, mod);
                return Nothing.Handle;
            }
            if (mod is not null && !Watched.Contains(mod))
            {
                if (!mod.TryOnRetiring(() => Retire(mod)))
                {
                    if (ModContext.RunsHere(mod)) throw new KilnUnavailableException(RowsCap, "the mod is unloading");
                    ModContext.LateCall(api, mod);
                    return Nothing.Handle;
                }
                Watched.Add(mod);
            }
            // the mod's own native owner (retired at its unload: kiln-markers drops its rules), else Kiln.Map's
            var owner = mod is { Owner: not 0 } ? mod.Owner : Own();
            var native = rules.Select(r => new MapNative.GameRule
            {
                Size = (uint)sizeof(MapNative.GameRule),
                Action = (uint)r.Action,
                Type = r.Type.Id,
                Value = r.Action switch
                {
                    MapGameMarkerAction.Retype => r.DrawAs.Id,
                    MapGameMarkerAction.Show => (uint)r.ShowAs,
                    _ => 0,
                },
            }).ToArray();
            var rc = Call(owner, native);
            switch (rc)
            {
                case MapNative.Ok: break;
                case MapNative.NotFound: throw new ArgumentException("a Retype rule draws as a type the icon catalog does not have", nameof(rules));
                case MapNative.InvalidArgument: throw new ArgumentException("kiln-markers refused the rules (an argument it does not take)", nameof(rules));
                case MapNative.Revoked:
                    // the mod went between the check above and the call
                    if (mod is { Gone: true } && ModContext.LateCall(api, mod)) return Nothing.Handle;
                    throw new KilnUnavailableException(RowsCap, "the mod is unloading");
                default:
                    var cap = rules.Length == 0 ? RowsCap : RulesCap;
                    throw new KilnUnavailableException(cap, Can(cap, out var w) ? $"kiln-markers answered {rc}" : w);
            }
            var h = new Handle(owner);
            if (native.Length == 0) Newest.Remove(owner);
            else Newest[owner] = h;
            return h;
        }
    }

    private static int Call(ulong owner, MapNative.GameRule[] rules)
    {
        if (SetOverride is { } o) return o(owner, rules);
        var t = MapNative.M2;
        if (t == null) return MapNative.Unavailable;
        fixed (MapNative.GameRule* p = rules) return t->SetGameRules(owner, rules.Length == 0 ? null : p, (uint)rules.Length);
    }

    private sealed class Handle(ulong owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (Lock)
            {
                if (!Newest.TryGetValue(owner, out var h) || !ReferenceEquals(h, this)) return;  // newer rules replaced these
                Newest.Remove(owner);
                try
                {
                    if (Call(owner, []) is var rc && rc != MapNative.Ok && rc != MapNative.Revoked)
                        MapCalls.Log(LogLevel.Warn, $"dropping the game markers' rules answered {rc}");
                }
                catch (Exception e)
                {
                    MapCalls.Log(LogLevel.Warn, $"dropping the game markers' rules failed: {e.Message}");
                }
            }
        }
    }

    internal static IReadOnlyList<MapGameMarkerRow> Rows()
    {
        MapNative.GameRow[] rows;
        if (RowsOverride is { } o) rows = o();
        else
        {
            if (!Can(RowsCap, out _)) return [];
            var t = MapNative.M2;
            uint count = 0;
            ulong step = 0;
            if (t == null || t->GameRows(null, 0, &count, &step) != MapNative.Ok || count == 0) return [];
            rows = new MapNative.GameRow[Math.Min(count, 1024u)];
            rows[0].Size = (uint)sizeof(MapNative.GameRow);
            fixed (MapNative.GameRow* p = rows)
                if (t->GameRows(p, (uint)rows.Length, &count, &step) != MapNative.Ok) return [];
            if (count < rows.Length) Array.Resize(ref rows, (int)count);
        }
        var list = new List<MapGameMarkerRow>(rows.Length);
        foreach (var r in rows)
            list.Add(new MapGameMarkerRow(new MarkerIcon(r.Type), new MarkerIcon(r.ShownType),
                r.Visibility <= 3 ? (MapGameMarkerVisibility)r.Visibility : MapGameMarkerVisibility.Visible,
                new WorldPosition(r.X, r.Y, r.Z), r.LocaId)
            {
                Removed = (r.Flags & MapNative.GameRowRemoved) != 0,
                Retyped = (r.Flags & MapNative.GameRowRetyped) != 0,
                ShownByRule = (r.Flags & MapNative.GameRowShown) != 0,
            });
        return list;
    }

    internal static IReadOnlyList<MapGameMarkerDetail> Details() => Can(RowsCap, out _)
        ? DetailsFrom(MapNative.Markers) : [];

    internal static IReadOnlyList<MapGameMarkerDetail> DetailsFrom(MapNative.MarkersTable* t)
    {
        if (t == null || t->Header.Size < MapNative.MarkersV3Size || t->GameRowsDetail == null) return [];
        // Native map storage has 1024 rows. One snapshot copy avoids the count/copy race.
        var rows = new MapNative.GameRowDetail[1024];
        rows[0].Size = (uint)sizeof(MapNative.GameRowDetail);
        uint count = 0;
        ulong step = 0;
        fixed (MapNative.GameRowDetail* p = rows)
            if (t->GameRowsDetail(p, (uint)rows.Length, &count, &step) != MapNative.Ok) return [];
        var result = new List<MapGameMarkerDetail>((int)Math.Min(count, (uint)rows.Length));
        for (var i = 0; i < rows.Length && i < count; ++i)
        {
            var r = rows[i].Marker;
            var marker = new MapGameMarkerRow(new MarkerIcon(r.Type), new MarkerIcon(r.ShownType),
                (MapGameMarkerVisibility)r.Visibility, new WorldPosition(r.X, r.Y, r.Z), r.LocaId)
            {
                Removed = (r.Flags & MapNative.GameRowRemoved) != 0,
                Retyped = (r.Flags & MapNative.GameRowRetyped) != 0,
                ShownByRule = (r.Flags & MapNative.GameRowShown) != 0,
            };
            string name;
            fixed (byte* text = rows[i].DisplayName)
            {
                var n = 0;
                while (n < 256 && text[n] != 0) ++n;
                name = System.Text.Encoding.UTF8.GetString(text, n);
            }
            result.Add(new MapGameMarkerDetail(marker, new EntityId(rows[i].Entity), name));
        }
        return result;
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            Newest.Clear();
            Watched.Clear();
        }
        CapOverride = null;
        SetOverride = null;
        RowsOverride = null;
    }
}
