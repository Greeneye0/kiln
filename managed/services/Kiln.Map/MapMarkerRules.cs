// SPDX-License-Identifier: MIT
// Rules for single markers of the game's map, whose rule shows, and the markers this character has not found, as a read
// (1.0, GitHub issue 453, points 2 and 5). Wraps kiln.markers.map v5 (native/core/abi/services/kiln_markers_map.h,
// kiln-markers.dll): a rule is data, kiln-markers matches it when the map's list or the rules changed and the game's icon
// draw looks its answer up in a native table, so no C# runs while the map draws. After Worst Map (GreeneyeDS,
// worst-map-mod-enshrouded, MIT). Nothing is saved. Testable: MapMarkerRuleCalls.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Kiln;

/// <summary>What a <see cref="MapMarkerRule"/> changes on a marker. Since 1.0.</summary>
[Flags]
public enum MapMarkerLook
{
    /// <summary>Nothing.</summary>
    None = 0,
    /// <summary>It is not drawn (<see cref="MapMarkerRule.Hide"/>).</summary>
    Hide = 1,
    /// <summary>Another marker type's picture (<see cref="MapMarkerRule.DrawAs"/>).</summary>
    DrawAs = 2,
    /// <summary>A picture of its own (<see cref="MapMarkerRule.Texture"/>).</summary>
    Texture = 4,
    /// <summary>The name in its tooltip (<see cref="MapMarkerRule.Title"/>).</summary>
    Title = 8,
    /// <summary>Its colour (<see cref="MapMarkerRule.Color"/>).</summary>
    Color = 16,
    /// <summary>How see-through it is (<see cref="MapMarkerRule.Opacity"/>).</summary>
    Opacity = 32,
    /// <summary>Its size (<see cref="MapMarkerRule.Size"/>).</summary>
    Size = 64,
    /// <summary>Its own type's picture where the game shows a quest's or a rumour's (<see cref="MapMarkerRule.KeepIcon"/>).</summary>
    KeepIcon = 128,
}

/// <summary>A rule for single markers of the game's map: which markers it is for (<see cref="Entity"/>, <see cref="Near"/>,
/// <see cref="Type"/>, <see cref="NameTag"/>, <see cref="When"/>: every one that is set must fit, and at least one must be
/// set) and what it changes (at least one). It is data: Kiln checks it when the map's markers or the rules change, not
/// while the map draws. <see cref="MapGameMarkers.SetMarkerRules"/>. Since 1.0.</summary>
/// <remarks>Not yet seen in a running game.</remarks>
public sealed record MapMarkerRule
{
    /// <summary>The marker of this entity (<see cref="MapGameMarkerDetail.Entity"/>); <see cref="EntityId.None"/>: any. An
    /// entity's id is a new one in every game session.</summary>
    public EntityId Entity { get; init; }

    /// <summary>The markers within <see cref="Radius"/> metres of this place, as the map shows it (the height does not
    /// count); null: anywhere.</summary>
    public WorldPosition? Near { get; init; }

    /// <summary>The distance for <see cref="Near"/> in metres, above 0. 1 by default.</summary>
    public float Radius { get; init; } = 1;

    /// <summary>The markers of this type, as the game wrote it (<see cref="MapGameMarkerRow.Type"/>);
    /// <see cref="MarkerIcon.None"/>: any.</summary>
    public MarkerIcon Type { get; init; }

    /// <summary>The markers with this name: the game's text id of it, the same number as <see cref="MapGameMarker.NameTag"/> and
    /// <see cref="MapGameMarkerRow.LocaId"/>; 0: any.</summary>
    public uint NameTag { get; init; }

    /// <summary>The markers this character knows this well: one or more of them. Null: any.</summary>
    public IReadOnlyCollection<MapGameMarkerVisibility>? When { get; init; }

    /// <summary>With several rules for one marker the higher number counts first (then the newest set, then the later rule of
    /// a set). 0 by default.</summary>
    public int Priority { get; init; }

    /// <summary>The marker is not drawn. Such a rule changes nothing else, and it counts only as the first of all rules for
    /// the marker: another mod's rule with a higher <see cref="Priority"/> keeps the marker on the map.</summary>
    public bool Hide { get; init; }

    /// <summary>It is drawn with this type's picture: one of <see cref="Markers.Icons"/> or a mod's own
    /// (<see cref="MapMarkerTypeHandle.Icon"/>), as <see cref="MapGameMarkerRule.DrawAs"/> does for a whole type;
    /// <see cref="MarkerIcon.None"/>: its own. At most one of <see cref="DrawAs"/>, <see cref="Texture"/> and
    /// <see cref="KeepIcon"/>.</summary>
    public MarkerIcon DrawAs { get; init; }

    /// <summary>It is drawn with this picture: the id of a UI texture of the game or of a mod's content
    /// (<see cref="MarkerIconInfo.Texture"/> is one). A picture file cannot be used here. <see cref="Guid.Empty"/>: none.</summary>
    public Guid Texture { get; init; }

    /// <summary>The name in its tooltip: one line, at most 128 bytes of UTF-8. Null: the game's.</summary>
    public string? Title { get; init; }

    /// <summary>Its colour (the alpha is not used: that is <see cref="Opacity"/>), or null for the game's. The game can colour
    /// only the pins a player places, and only with its 8 pin colours (the nearest is taken): use it with a
    /// <see cref="DrawAs"/> of that kind (<c>icon_chest</c> and the other <c>icon_*</c>). Every other picture keeps its own colours, and only the
    /// dot it shrinks to when the map is zoomed out takes this one.</summary>
    public Color? Color { get; init; }

    /// <summary>How see-through it is: 0 cannot be seen, 1 is as the game draws it. Null: the game's.</summary>
    public float? Opacity { get; init; }

    /// <summary>Its size as a multiple of the game's, above 0. Its hover and click area keep the game's size. Null: the
    /// game's.</summary>
    public float? Size { get; init; }

    /// <summary>It keeps its own type's picture where the game shows the one of a quest or a rumour instead.</summary>
    public bool KeepIcon { get; init; }

    /// <summary>What this rule changes.</summary>
    public MapMarkerLook Changes =>
        (Hide ? MapMarkerLook.Hide : 0) | (DrawAs.Id != 0 ? MapMarkerLook.DrawAs : 0) | (Texture != Guid.Empty ? MapMarkerLook.Texture : 0) |
        (Title is not null ? MapMarkerLook.Title : 0) | (Color is not null ? MapMarkerLook.Color : 0) |
        (Opacity is not null ? MapMarkerLook.Opacity : 0) | (Size is not null ? MapMarkerLook.Size : 0) | (KeepIcon ? MapMarkerLook.KeepIcon : 0);
}

/// <summary>One rule that changes one marker of the map now (<see cref="MapGameMarkers.MarkerRulesShowing"/>). Since
/// 1.0.</summary>
/// <param name="ModId">The mod whose rule it is; "kiln" when no mod's.</param>
/// <param name="ModName">That mod's name for players. Never null or empty.</param>
/// <param name="Group">The name of the set it is in (<see cref="MapGameMarkers.SetMarkerRules"/>).</param>
/// <param name="Index">Its place in that set, from 0.</param>
/// <param name="Gives">What of the marker's look comes from this rule: less than the rule changes when a rule before it
/// already gave a part.</param>
/// <param name="Entity">The marker's entity, or <see cref="EntityId.None"/> when it has none.</param>
/// <param name="Type">The type the game wrote.</param>
/// <param name="Position">Where the marker is.</param>
/// <param name="NameTag">The game's text id of its name (0: none), the same number as
/// <see cref="MapGameMarkerRow.LocaId"/>.</param>
public sealed record MapMarkerRuleHit(string ModId, string ModName, string Group, int Index, MapMarkerLook Gives,
    EntityId Entity, MarkerIcon Type, WorldPosition Position, uint NameTag)
{
    /// <summary>The marker's name in the game, without any rule's title: the game's text of <see cref="NameTag"/>, else its
    /// type's. Never null or empty.</summary>
    public string DisplayName => DisplayNames.GameText(NameTag) ?? MapGameMarkerCalls.TypeName(Type.Id).Name;
}

/// <summary>What became of a <see cref="MapMarkerRuleSet"/>. Since 1.0.</summary>
public enum MapMarkerRuleSetState
{
    /// <summary>Its rules count.</summary>
    Active = 0,
    /// <summary>Over: disposed, or <see cref="MapGameMarkers.ClearMarkerRules"/>.</summary>
    Removed = 1,
    /// <summary>Over: the mod set another one with that name.</summary>
    Replaced = 2,
    /// <summary>Over: a rule of it names an <see cref="MapMarkerRule.Entity"/>, and the world those ids belong to ended. Read
    /// the entities of the new world and set the rules again.</summary>
    WorldEnded = 3,
    /// <summary>Over: the mod unloaded.</summary>
    ModUnloaded = 4,
}

/// <summary>A mod's set of rules for single markers (<see cref="MapGameMarkers.SetMarkerRules"/>). It counts in every world until
/// it is disposed, the mod sets another one with that name or the mod unloads. A set with a rule for an
/// <see cref="MapMarkerRule.Entity"/> also ends with the world, whose entity ids are new ones in the next.
/// <see cref="State"/> says which it was. Every member works on any thread. Since 1.0.</summary>
public sealed class MapMarkerRuleSet : IDisposable
{
    internal MapMarkerRuleSet(string group, ulong owner, uint number, MapMarkerRuleSetState state)
    {
        Group = group;
        (Owner, Number, Ended) = (owner, number, state);
    }

    internal ulong Owner { get; }
    internal uint Number { get; }  // the group's, as kiln-markers knows it
    internal ulong Order { get; set; }  // kiln-markers' number of this set, 0: not known
    internal MapMarkerRuleSetState Ended { get; set; }  // under MapMarkerRuleCalls' lock

    /// <summary>The set's name ("" by default).</summary>
    public string Group { get; }

    /// <summary>Whether its rules count, and else why not any more.</summary>
    [AnyThread]
    public MapMarkerRuleSetState State => MapMarkerRuleCalls.StateOf(this);

    /// <summary><see cref="State"/> is <see cref="MapMarkerRuleSetState.Active"/>.</summary>
    [AnyThread]
    public bool IsAlive => State == MapMarkerRuleSetState.Active;

    /// <summary>Why it is over, in plain words; "" while <see cref="IsAlive"/>.</summary>
    [AnyThread]
    public string Reason => State switch
    {
        MapMarkerRuleSetState.Active => "",
        MapMarkerRuleSetState.Replaced => "the mod set other rules with that name",
        MapMarkerRuleSetState.WorldEnded => "the world ended, and a rule names an entity of it",
        MapMarkerRuleSetState.ModUnloaded => "the mod unloaded",
        _ => "it was taken away",
    };

    /// <summary>Drops the set, if it is still there. Calling it again does nothing.</summary>
    [AnyThread]
    public void Dispose() => MapMarkerRuleCalls.Drop(this);

    /// <inheritdoc/>
    public override string ToString() => $"marker rules '{Group}': {State}";
}

public static partial class MapGameMarkers
{
    /// <summary>The most rules one set may have (<see cref="SetMarkerRules"/>).</summary>
    public const int MaxMarkerRules = MapNative.MarkerRulesMax;

    /// <summary><see cref="SetMarkerRules"/> works here: hiding a marker and giving it a title. The other changes also need
    /// <see cref="MarkerLooksAvailable"/>. Since 1.0.</summary>
    [AnyThread, CapabilityGuard("markers.game_rows", "markers.game_rules")]
    public static bool MarkerRulesAvailable => MarkerRulesUnavailableReason.Length == 0;

    /// <summary>Why <see cref="SetMarkerRules"/> is refused here ("" when it works). Since 1.0.</summary>
    [AnyThread]
    public static string MarkerRulesUnavailableReason => MapMarkerRuleCalls.WhyNot(MapGameMarkerCalls.RowsCap, MapGameMarkerCalls.RulesCap);

    /// <summary>A rule's picture, colour, fade and size show here (capability <c>markers.marker_looks</c>). Where this is
    /// false a rule is kept, and only hides and titles. Since 1.0.</summary>
    [AnyThread, CapabilityGuard("markers.game_rows", "markers.game_rules", "markers.marker_looks")]
    public static bool MarkerLooksAvailable => MarkerLooksUnavailableReason.Length == 0;

    /// <summary>Why a rule's picture, colour, fade and size do not show here ("" when they do). Since 1.0.</summary>
    [AnyThread]
    public static string MarkerLooksUnavailableReason =>
        MapMarkerRuleCalls.WhyNot(MapGameMarkerCalls.RowsCap, MapGameMarkerCalls.RulesCap, MapMarkerRuleCalls.LooksCap);

    /// <summary>Sets this mod's rules for single markers of the game, in place of the set of the same name it had, from the
    /// next client step until the handle is disposed or the mod unloads. They stay when the player changes world, as the rules
    /// of <see cref="SetRules(MapGameMarkerRule[])"/> do; only a set with a rule for an <see cref="MapMarkerRule.Entity"/> ends
    /// with its world. They change what this player's map draws and nothing else: no other player's map, nothing in the save. A player's own pins and Kiln's markers are never changed by them.
    /// They come on top of the rules for whole types (<see cref="SetRules(MapGameMarkerRule[])"/>). Several rules can give one
    /// marker different parts of its look; for one part the first rule counts: the higher <see cref="MapMarkerRule.Priority"/>,
    /// then the newest set, then the later rule of a set. Any thread.</summary>
    /// <param name="rules">At most <see cref="MaxMarkerRules"/>.</param>
    /// <param name="group">A name for this set, when the mod keeps several ("" by default).</param>
    /// <returns>The set: dispose it to drop the rules, ask it whether they still count.</returns>
    /// <exception cref="ArgumentException">Too many rules, or a rule that is null, is for no marker, changes nothing, or has
    /// a value outside what its property says; or a <see cref="MapMarkerRule.DrawAs"/> that is no marker type.</exception>
    /// <exception cref="KilnUnavailableException"><c>markers.game_rows</c> or <c>markers.game_rules</c> is off here (see
    /// <see cref="MarkerRulesUnavailableReason"/>), or a rule has a <see cref="MapMarkerRule.DrawAs"/> and
    /// <see cref="Markers.Icons"/> is not ready yet.</exception>
    /// <seealso cref="MarkerRulesShowing"/>
    /// <remarks>Not yet seen in a running game. Since 1.0.</remarks>
    [AnyThread, RequiresCapability("markers.game_rows"), RequiresCapability("markers.game_rules")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose rules these are
    public static MapMarkerRuleSet SetMarkerRules(IEnumerable<MapMarkerRule> rules, string group = "")
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(group);
        var native = MapMarkerRuleCalls.Native(rules);
        // a late call changes no rules; a live mod's own thread is that mod's, so its unload drops them
        var late = !ModContext.TryCaller("MapGameMarkers.SetMarkerRules", Assembly.GetCallingAssembly(), out var mod);
        return MapMarkerRuleCalls.Set("MapGameMarkers.SetMarkerRules", native, group, mod, late);
    }

    /// <summary>Drops this mod's set of rules of that name (<see cref="SetMarkerRules"/>); its other sets stay. Any
    /// thread. Since 1.0.</summary>
    /// <param name="group">The set's name ("" by default).</param>
    /// <exception cref="KilnUnavailableException"><c>markers.game_rows</c> is off here.</exception>
    [AnyThread, RequiresCapability("markers.game_rows")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose rules these are
    public static void ClearMarkerRules(string group = "")
    {
        ArgumentNullException.ThrowIfNull(group);
        var late = !ModContext.TryCaller("MapGameMarkers.ClearMarkerRules", Assembly.GetCallingAssembly(), out var mod);
        MapMarkerRuleCalls.Set("MapGameMarkers.ClearMarkerRules", [], group, mod, late);
    }

    /// <summary>The rules of all mods that change a marker of the map now, marker by marker, the first rule first, with what
    /// each one gives. Kiln keeps it while it is asked for: the first read may be empty, the next client step has it. Empty
    /// where <see cref="MarkerRulesAvailable"/> is false. Any thread. Since 1.0.</summary>
    [AnyThread]
    public static IReadOnlyList<MapMarkerRuleHit> MarkerRulesShowing => MapMarkerRuleCalls.Showing();

    /// <summary><see cref="WatchHidden"/> works here (capability <c>markers.game_hidden</c>). Since 1.0.</summary>
    [AnyThread, CapabilityGuard("markers.game_rows", "markers.game_hidden")]
    public static bool CanWatchHidden => MapMarkerRuleCalls.WhyNot(MapGameMarkerCalls.RowsCap, MapGameMarkerCalls.HiddenCap).Length == 0;

    /// <summary>While the handle is held, <see cref="Current"/> and <see cref="Details"/> also list the markers this
    /// character has not found (<see cref="MapGameMarkerVisibility.Hidden"/>, with <see cref="MapGameMarkerRow.Removed"/> set:
    /// they are not drawn). The map does not change, so a mod can count what is left to find. To draw them, use
    /// <see cref="MapGameMarkerRule.Show"/>. It ends with the handle or the mod. Any thread.</summary>
    /// <exception cref="KilnUnavailableException"><c>markers.game_rows</c> or <c>markers.game_hidden</c> is off here
    /// (<see cref="CanWatchHidden"/>).</exception>
    /// <remarks>Not yet seen in a running game. Since 1.0.</remarks>
    [AnyThread, RequiresCapability("markers.game_rows"), RequiresCapability("markers.game_hidden")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose watch this is
    public static IDisposable WatchHidden()
    {
        var late = !ModContext.TryCaller("MapGameMarkers.WatchHidden", Assembly.GetCallingAssembly(), out var mod);
        return MapMarkerRuleCalls.Watch(mod, late);
    }

    /// <summary>What this character knows of an entity's marker: not found yet (<see cref="MapGameMarkerVisibility.Hidden"/>,
    /// only while a mod holds <see cref="WatchHidden"/>), a hint, found or done. Null when the map has no marker of that
    /// entity, and where <see cref="Details"/> is empty. For many markers read <see cref="Details"/> once. Any thread. Since
    /// 1.0.</summary>
    /// <param name="entity">The entity (<see cref="MapGameMarkerDetail.Entity"/>).</param>
    [AnyThread]
    public static MapGameMarkerVisibility? KnowledgeOf(EntityId entity)
    {
        if (entity.IsNone) return null;
        foreach (var d in MapMarkerRuleCalls.DetailsOverride?.Invoke() ?? Details)
            if (d.Entity == entity) return d.Marker.Visibility;
        return null;
    }
}

internal static unsafe class MapMarkerRuleCalls
{
    public const string LooksCap = "markers.marker_looks";

    /// <summary>Tests: set_marker_rules (owner, group, rules) -> rc, watch_hidden (owner, on) -> rc, marker_rule_hits and the
    /// detailed rows.</summary>
    internal static Func<ulong, uint, MapNative.MarkerRule[], int>? SetOverride;
    internal static Func<ulong, uint, ulong>? OrderOverride;  // marker_rules_order (owner, group) -> the set's number
    internal static Func<bool>? IconsReadyOverride;
    internal static Func<ulong, uint, int>? WatchOverride;
    internal static Func<MapNative.MarkerRuleHit[]>? HitsOverride;
    internal static Func<IReadOnlyList<MapGameMarkerDetail>>? DetailsOverride;

    private static readonly object Lock = new();
    private static readonly Dictionary<(ulong Owner, uint Group), MapMarkerRuleSet> Newest = new();
    private static readonly Dictionary<ulong, int> Watches = new();  // the handles held, by owner
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    // a set's name is a number to kiln-markers; a name keeps its number for the life of the process
    private static readonly Dictionary<string, uint> Groups = new(StringComparer.Ordinal) { [""] = 0 };
    private static readonly List<string> GroupNames = [""];
    private static ulong _owner;

    internal static int HeldCount
    {
        get { lock (Lock) return Newest.Count + Watches.Count; }
    }

    /// <summary>The first of <paramref name="caps"/> that is off, as a reason; "" when all are on.</summary>
    internal static string WhyNot(params ReadOnlySpan<string> caps) => FirstOff(out var why, caps) is null ? "" : why;

    private static string? FirstOff(out string why, params ReadOnlySpan<string> caps)
    {
        why = "";
        foreach (var cap in caps)
            if (!MapGameMarkerCalls.Can(cap, out why)) return cap;
        if (MapGameMarkerCalls.CapOverride is null && MapNative.M5 == null)
        {
            why = "this kiln-markers.dll's kiln.markers.map is older than v5 (1.0)";
            return caps[^1];
        }
        return null;
    }

    private static void Require(params ReadOnlySpan<string> caps)
    {
        if (FirstOff(out var why, caps) is { } cap) throw new KilnUnavailableException(cap, why);
    }

    private static void Retire(ModContext mod)
    {
        lock (Lock)
        {
            Watched.Remove(mod);
            if (mod.Owner == 0) return;
            foreach (var k in Newest.Keys.Where(k => k.Owner == mod.Owner).ToArray()) End(k, MapMarkerRuleSetState.ModUnloaded);
            Watches.Remove(mod.Owner);
        }
    }

    private static ulong Own()
    {
        if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.map");
        return _owner;
    }

    private sealed class Nothing : IDisposable
    {
        internal static readonly Nothing Handle = new();

        public void Dispose() { }
    }

    /// <summary>The rules as kiln-markers takes them; an <see cref="ArgumentException"/> names the first bad one.</summary>
    internal static MapNative.MarkerRule[] Native(IEnumerable<MapMarkerRule> rules)
    {
        var list = new List<MapNative.MarkerRule>();
        foreach (var r in rules)
        {
            var at = $"rule {list.Count}";
            if (r is null) throw new ArgumentException($"{at} is null", nameof(rules));
            if (list.Count == MapNative.MarkerRulesMax) throw new ArgumentException($"at most {MapNative.MarkerRulesMax} rules in a set", nameof(rules));
            list.Add(Native(r, at));
        }
        return list.ToArray();
    }

    private static MapNative.MarkerRule Native(MapMarkerRule r, string at)
    {
        ArgumentException Bad(string what) => new($"{at}: {what}", "rules");
        MapNative.MarkerRule n = default;
        n.Size = (uint)sizeof(MapNative.MarkerRule);
        n.Priority = r.Priority;
        if (!r.Entity.IsNone)
        {
            n.Match |= MapNative.MatchEntity;
            n.Entity = r.Entity.Value;
        }
        if (r.Near is { } near)
        {
            if (!(Math.Abs(near.X) < 1e6 && Math.Abs(near.Z) < 1e6)) throw Bad("Near is not a place in the world");
            if (!float.IsFinite(r.Radius) || !(r.Radius > 0)) throw Bad("Radius must be a number above 0");
            n.Match |= MapNative.MatchPosition;
            (n.X, n.Y, n.Z, n.Radius) = (near.X, double.IsFinite(near.Y) ? near.Y : 0, near.Z, r.Radius);
        }
        if (r.Type.Id != 0)
        {
            n.Match |= MapNative.MatchType;
            n.Type = r.Type.Id;
        }
        if (r.NameTag != 0)
        {
            n.Match |= MapNative.MatchLoca;
            n.LocaId = r.NameTag;
        }
        if (r.When is { } when)
        {
            foreach (var v in when)
                n.Visibility |= v is >= MapGameMarkerVisibility.Hidden and <= MapGameMarkerVisibility.Completed
                    ? 1u << (int)v : throw Bad($"When has {v}, which is not a visibility");
            if (n.Visibility == 0) throw Bad("When is empty (null means any)");
            n.Match |= MapNative.MatchVisibility;
        }
        if (n.Match == 0) throw Bad("it names no marker: set Entity, Near, Type, NameTag or When");

        var look = r.Changes;
        if (look == MapMarkerLook.None) throw Bad("it changes nothing: set Hide, DrawAs, Texture, Title, Color, Opacity, Size or KeepIcon");
        if (r.Hide && look != MapMarkerLook.Hide) throw Bad("Hide goes alone");
        if (System.Numerics.BitOperations.PopCount((uint)(look & (MapMarkerLook.DrawAs | MapMarkerLook.Texture | MapMarkerLook.KeepIcon))) > 1)
            throw Bad("at most one of DrawAs, Texture and KeepIcon");
        if (r.Opacity is { } o && !(o is >= 0 and <= 1)) throw Bad("Opacity must be from 0 to 1");
        if (r.Size is { } s && !(float.IsFinite(s) && s > 0)) throw Bad("Size must be a number above 0");
        n.Look = (uint)look;
        n.Icon = r.DrawAs.Id;
        n.Image = r.Texture;
        n.Rgba = r.Color?.Rgba ?? 0;
        n.Opacity = r.Opacity ?? 0;
        n.Scale = r.Size ?? 0;
        if (r.Title is { } title)
        {
            if (LineProblem(title) is { } problem) throw Bad("Title " + problem);
            MapNative.Put(title, n.Title, 136);
        }
        return n;
    }

    /// <summary>What is wrong with a text for the map (1 to 128 bytes of UTF-8 on one line), or null.</summary>
    internal static string? LineProblem(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "must not be blank";
        foreach (var c in text)
            if (char.IsControl(c) || c is '\u2028' or '\u2029') return "must be one line without control characters";
        return Encoding.UTF8.GetByteCount(text) > 128 ? "is longer than 128 bytes of UTF-8" : null;
    }

    /// <summary>The native owner for a call of <paramref name="mod"/>, watched for its unload (under Lock); null: the call is
    /// late and does nothing.</summary>
    private static ulong? OwnerFor(string api, ModContext? mod)
    {
        if (mod is { Alive: false } || (mod is not null && !Watched.Contains(mod) && !mod.TryOnRetiring(() => Retire(mod))))
        {
            // a mod that went since its lookup changes nothing
            ModContext.LateCall(api, mod);
            return null;
        }
        if (mod is not null) Watched.Add(mod);
        // the mod's own native owner (retired at its unload: kiln-markers drops what it set), else Kiln.Map's
        return mod is { Owner: not 0 } ? mod.Owner : Own();
    }

    internal static MapMarkerRuleSet Set(string api, MapNative.MarkerRule[] rules, string group, ModContext? mod, bool late)
    {
        const string rows = MapGameMarkerCalls.RowsCap, able = MapGameMarkerCalls.RulesCap;
        MapMarkerRuleSet Over(MapMarkerRuleSetState why) => new(group, 0, 0, why);
        lock (Lock)
        {
            if (late) return Over(MapMarkerRuleSetState.ModUnloaded);
            if (rules.Length == 0) Require(rows);
            else Require(rows, able);
            if (OwnerFor(api, mod) is not { } owner) return Over(MapMarkerRuleSetState.ModUnloaded);
            if (!Groups.TryGetValue(group, out var g))
            {
                if (rules.Length == 0) return Over(MapMarkerRuleSetState.Removed);  // no set of that name was ever made
                g = (uint)GroupNames.Count;
                Groups.Add(group, g);
                GroupNames.Add(group);
            }
            if (Newest.TryGetValue((owner, g), out var before)) StateOf(before);  // what it was before this call
            var rc = Call(owner, g, rules);
            switch (rc)
            {
                case MapNative.Ok: break;
                case MapNative.NotFound:
                    throw IconsReady() ? new ArgumentException("a rule's DrawAs is no marker type", nameof(rules))
                        : new KilnUnavailableException(able, "the game's icons are not loaded yet (wait for Markers.CatalogChanged, or check Markers.Icons.IsReady)");
                case MapNative.InvalidArgument: throw new ArgumentException("kiln-markers refused the rules (an argument it does not take)", nameof(rules));
                case MapNative.Revoked:  // the mod went between the check above and the call
                    ModContext.LateCall(api, mod);
                    return Over(MapMarkerRuleSetState.ModUnloaded);
                default:
                    if (WhyNot(rows, able) is { Length: > 0 } w) throw new KilnUnavailableException(able, w);
                    // the world ended during the call: its entity ids are nobody's now
                    if (Array.Exists(rules, static r => (r.Match & MapNative.MatchEntity) != 0)) return Over(MapMarkerRuleSetState.WorldEnded);
                    throw new KilnUnavailableException(able, $"kiln-markers answered {rc}");
            }
            End((owner, g), rules.Length == 0 ? MapMarkerRuleSetState.Removed : MapMarkerRuleSetState.Replaced);
            if (rules.Length == 0) return Over(MapMarkerRuleSetState.Removed);
            return Newest[(owner, g)] = new MapMarkerRuleSet(group, owner, g, MapMarkerRuleSetState.Active) { Order = OrderOf(owner, g) };
        }
    }

    private static bool IconsReady() => IconsReadyOverride?.Invoke() ?? Markers.Icons.IsReady;

    // under Lock. A set that went with its world before says that, not what came after.
    private static void End((ulong Owner, uint Group) key, MapMarkerRuleSetState why)
    {
        if (Newest.TryGetValue(key, out var set) && set.Ended == MapMarkerRuleSetState.Active) set.Ended = why;
        Newest.Remove(key);
    }

    /// <summary>What became of a set. kiln-markers drops the sets with entities itself when a world ends, so it is asked.</summary>
    internal static MapMarkerRuleSetState StateOf(MapMarkerRuleSet set)
    {
        lock (Lock)
        {
            if (set.Ended == MapMarkerRuleSetState.Active && OrderOf(set.Owner, set.Number) != set.Order)
            {
                Newest.Remove((set.Owner, set.Number));
                set.Ended = MapMarkerRuleSetState.WorldEnded;
            }
            return set.Ended;
        }
    }

    internal static void Drop(MapMarkerRuleSet set)
    {
        lock (Lock)
        {
            if (StateOf(set) != MapMarkerRuleSetState.Active) return;
            End((set.Owner, set.Number), MapMarkerRuleSetState.Removed);
            Said(Call(set.Owner, set.Number, []), "the marker rules");
        }
    }

    /// <summary>kiln-markers' number of the set an owner has with that name; 0: none.</summary>
    private static ulong OrderOf(ulong owner, uint group)
    {
        if (OrderOverride is { } o) return o(owner, group);
        var t = MapNative.M5;
        ulong order = 0;
        return t != null && t->MarkerRulesOrder(owner, group, &order) == MapNative.Ok ? order : 0;
    }

    internal static IDisposable Watch(ModContext? mod, bool late)
    {
        const string api = "MapGameMarkers.WatchHidden", rows = MapGameMarkerCalls.RowsCap, hidden = MapGameMarkerCalls.HiddenCap;
        lock (Lock)
        {
            if (late) return Nothing.Handle;
            Require(rows, hidden);
            if (OwnerFor(api, mod) is not { } owner) return Nothing.Handle;
            var held = Watches.GetValueOrDefault(owner);
            if (held == 0)
                switch (CallWatch(owner, 1))
                {
                    case MapNative.Ok: break;
                    case MapNative.Revoked:
                        ModContext.LateCall(api, mod);
                        return Nothing.Handle;
                    case var rc: throw new KilnUnavailableException(hidden, WhyNot(rows, hidden) is { Length: > 0 } w ? w : $"kiln-markers answered {rc}");
                }
            Watches[owner] = held + 1;
            return new Handle(() =>
            {
                if (!Watches.TryGetValue(owner, out var n)) return;  // the mod unloaded
                if (n > 1)
                {
                    Watches[owner] = n - 1;
                    return;
                }
                Watches.Remove(owner);
                Said(CallWatch(owner, 0), "the watch for markers not found");
            });
        }
    }

    private static void Said(int rc, string what)
    {
        if (rc is not (MapNative.Ok or MapNative.Revoked)) MapCalls.Log(LogLevel.Warn, $"dropping {what} answered {rc}");
    }

    private static int Call(ulong owner, uint group, MapNative.MarkerRule[] rules)
    {
        if (SetOverride is { } o) return o(owner, group, rules);
        var t = MapNative.M5;
        if (t == null) return rules.Length == 0 ? MapNative.Ok : MapNative.Unavailable;
        fixed (MapNative.MarkerRule* p = rules) return t->SetMarkerRules(owner, group, rules.Length == 0 ? null : p, (uint)rules.Length);
    }

    private static int CallWatch(ulong owner, uint on)
    {
        if (WatchOverride is { } o) return o(owner, on);
        var t = MapNative.M5;
        return t == null ? MapNative.Unavailable : t->WatchHidden(owner, on);
    }

    /// <summary>Runs <paramref name="drop"/> once, under Lock.</summary>
    private sealed class Handle(Action drop) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (Lock)
            {
                try { drop(); }
                catch (Exception e) { MapCalls.Log(LogLevel.Warn, $"dropping a map marker handle failed: {e.Message}"); }
            }
        }
    }

    internal static IReadOnlyList<MapMarkerRuleHit> Showing()
    {
        if (WhyNot(MapGameMarkerCalls.RowsCap).Length != 0) return [];
        var hits = HitsOverride?.Invoke() ?? ReadHits();
        if (hits.Length == 0) return [];
        string[] names;
        lock (Lock) names = GroupNames.ToArray();
        var list = new MapMarkerRuleHit[hits.Length];
        for (var i = 0; i < hits.Length; i++)
        {
            ref var h = ref hits[i];
            var (id, name) = ModContext.ModOfOwner(h.Owner) ?? ("kiln", "Kiln");
            list[i] = new MapMarkerRuleHit(id, string.IsNullOrWhiteSpace(name) ? id : name,
                h.Group < names.Length ? names[(int)h.Group] : $"{h.Group}", (int)h.Rule, (MapMarkerLook)h.Gives,
                new EntityId(h.Entity), new MarkerIcon(h.Type), new WorldPosition(h.X, h.Y, h.Z), h.LocaId);
        }
        return list;
    }

    private static MapNative.MarkerRuleHit[] ReadHits()
    {
        var t = MapNative.M5;
        uint count = 0;
        ulong step = 0;
        if (t == null || t->MarkerRuleHits(null, 0, &count, &step) != MapNative.Ok || count == 0) return [];
        var hits = new MapNative.MarkerRuleHit[count];
        hits[0].Size = (uint)sizeof(MapNative.MarkerRuleHit);
        fixed (MapNative.MarkerRuleHit* p = hits)
            if (t->MarkerRuleHits(p, (uint)hits.Length, &count, &step) != MapNative.Ok) return [];
        if (count < hits.Length) Array.Resize(ref hits, (int)count);
        return hits;
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            Newest.Clear();
            Watches.Clear();
            Watched.Clear();
        }
        SetOverride = null;
        OrderOverride = null;
        IconsReadyOverride = null;
        WatchOverride = null;
        HitsOverride = null;
        DetailsOverride = null;
    }
}
