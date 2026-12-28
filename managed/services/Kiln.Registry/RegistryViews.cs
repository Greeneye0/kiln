// SPDX-License-Identifier: MIT
// One read-only view over every registry and every other resource type the game has (kiln.registry.view,
// native/core/abi/services/kiln_registry_view.h; docs/kiln/modding/registries/views.md). Stable views are the registries:
// they read what the registry resolved, mapped and proven per game build, and are written through Registries.Change and
// Mod.OnRegistry as before. Advanced views are every other resource type of the running build (quests, NPC dialogs,
// materials, UI data), with Kiln names derived from the game's reflection and kept by Kiln's alias table across game updates:
// verified per game build, read-only. A field a registry covers says so (CoveredBy), the stable way to the same data.
// Since 0.2.0-dev.32 (dev.32 J1).
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Kiln.Registry;

/// <summary>How far a view's names and fields are promised (the tiers of docs/kiln/modding/tiers.md).</summary>
[Experimental("KILNX031")]
public enum RegistryViewTier
{
    /// <summary>A registry: Kiln's schema, mapped and proven per game build; survives game updates, frozen with API 1.0.0.</summary>
    Stable = 0,
    /// <summary>Derived from the game's reflection: verified per game build, a field refused per entry when its member no
    /// longer resolves; no promise across game updates beyond Kiln's alias table.</summary>
    Advanced = 1,
}

/// <summary>A field's value kind in a view.</summary>
[Experimental("KILNX031")]
public enum RegistryViewFieldType
{
    /// <summary>A whole number.</summary>
    Int,
    /// <summary>A number.</summary>
    Float,
    /// <summary>True or false.</summary>
    Bool,
    /// <summary>One Kiln name of a fixed set.</summary>
    Enum,
    /// <summary>Any of a fixed set of Kiln names.</summary>
    Flags,
    /// <summary>Seconds.</summary>
    Time,
    /// <summary>An entry of another view, by its Kiln id (or the GUID text when no view has it).</summary>
    Id,
    /// <summary>Text.</summary>
    Text,
    /// <summary>A list (see <see cref="RegistryViewField.Element"/>).</summary>
    List,
    /// <summary>A group of fields.</summary>
    Struct,
    /// <summary>A member the view cannot read in this release (<see cref="RegistryViewField.Reason"/> says why).</summary>
    Unread,
    /// <summary>A member that holds one of several kinds of value (a template's components, a sequence's events, a collider's
    /// shapes): its kinds are <see cref="RegistryViewField.Kinds"/>, each with fields of its own (<see cref="RegistryView.Kind"/>).
    /// A path names one kind with a selector: <c>"components[lifeTime].lifeTime"</c>; a list of them has this element type.
    /// Since 0.2.0-dev.32.</summary>
    Variant,
}

/// <summary>Whether a field can be read on this game build.</summary>
[Experimental("KILNX031")]
public enum RegistryViewFieldState
{
    /// <summary>An advanced field whose member resolves on this build.</summary>
    Readable,
    /// <summary>An advanced field of a kind the view cannot read (a variant, an optional, a configuration list).</summary>
    Unread,
    /// <summary>A game build removed its member: refused, the name never given to another member.</summary>
    Removed,
    /// <summary>A registry field mapped and proven on this build.</summary>
    Mapped,
    /// <summary>A registry field Kiln has no mapping for on this build.</summary>
    Unmapped,
    /// <summary>A registry field whose mapping is not proven on this build.</summary>
    Unproven,
}

/// <summary>One field of a view.</summary>
/// <param name="Path">Its Kiln path (<c>"xpReward"</c>, <c>"rewardItems[].count"</c>); read an element with an index
/// (<c>"rewardItems[2].count"</c>).</param>
/// <param name="Type">Its value kind.</param>
/// <param name="Element">A list's element kind (<see cref="RegistryViewFieldType.Struct"/>: its fields are rows
/// <c>"&lt;list&gt;[].&lt;field&gt;"</c>); null for other fields.</param>
/// <param name="Values">An enum's or flags' Kiln names.</param>
/// <param name="Ref">An id field: the view whose entries it names; null when none.</param>
/// <param name="ReadOnly">No edit takes it here: a registry's read-only fields, and every advanced field but one a registry field
/// maps one to one over its own entries (<see cref="RegistryViewField.Entry"/>, <see cref="RegistryViewField.Exact"/>), which <see cref="RegistryStage.View"/> edits as
/// that registry field (since 0.2.0-dev.32).</param>
/// <param name="State">Whether it reads on this build.</param>
/// <param name="Reason">Why it does not, in Kiln words; null when it does.</param>
/// <param name="CoveredBy">The registry field over the same member (<c>"items.maxStack"</c>): the stable way to read and
/// write it; of several, the one that maps the member one to one, else the one whose own member it is (never a formula that
/// only reads it); null when none.</param>
/// <param name="Exact">CoveredBy holds the same number or true/false, one to one: not a value computed through a formula,
/// an enum's or flags' own Kiln names, or another conversion.</param>
[Experimental("KILNX031")]
public sealed record RegistryViewField(string Path, RegistryViewFieldType Type, RegistryViewFieldType? Element,
    IReadOnlyList<string> Values, string? Ref, bool ReadOnly, RegistryViewFieldState State, string? Reason, string? CoveredBy, bool Exact)
{
    /// <summary>It reads on this build (<see cref="RegistryViewFieldState.Readable"/> or <see cref="RegistryViewFieldState.Mapped"/>).</summary>
    public bool Readable => State is RegistryViewFieldState.Readable or RegistryViewFieldState.Mapped;

    /// <summary>A <see cref="RegistryViewFieldType.Variant"/> field (or a list of them): the Kiln names of the kinds of value it
    /// holds (<c>"lifeTime"</c>, <c>"level"</c>), each with fields of its own (<see cref="RegistryView.Kind"/>); empty for other
    /// fields. Since 0.2.0-dev.32.</summary>
    public IReadOnlyList<string> Kinds { get; init; } = [];

    /// <summary>Kind names this field does not give on this build, with the reason (a name two of its types derive: use one of
    /// the names they got instead). Since 0.2.0-dev.32.</summary>
    public IReadOnlyDictionary<string, string> KindsRefused { get; init; } = new Dictionary<string, string>();

    /// <summary>Registry fields that map one element of this field (an index, the k-th of a kind):
    /// <c>"components[level].dataStorage[0]"</c> is <c>creatures.level</c>. <see cref="CoveredBy"/> names a field that maps the
    /// whole row. Since 0.2.0-dev.32.</summary>
    public IReadOnlyList<RegistryViewCover> Covers { get; init; } = [];

    /// <summary><see cref="CoveredBy"/>'s registry has this view's entries as its own (the impacts, creatures and storage
    /// registries' entries are templates): an edit through the view (<see cref="RegistryStage.View"/>) is that entry's edit.
    /// Since 0.2.0-dev.32.</summary>
    public bool Entry { get; init; }
}

/// <summary>A registry field that maps one element of a view field (<see cref="RegistryViewField.Covers"/>). Since 0.2.0-dev.32.</summary>
/// <param name="At">The view path it maps, with its index or kind (<c>"components[level].dataStorage[0]"</c>).</param>
/// <param name="By">The registry field (<c>"creatures.level"</c>).</param>
/// <param name="Exact">It holds the same number or true/false (see <see cref="RegistryViewField.Exact"/>).</param>
/// <param name="Entry">Its registry's entries are this view's (see <see cref="RegistryViewField.Entry"/>).</param>
/// <param name="Writable">An edit through the view takes it (<see cref="RegistryStage.View"/>): exact, over the registry's own
/// entries, and a registry field that takes edits.</param>
[Experimental("KILNX031")]
public sealed record RegistryViewCover(string At, string By, bool Exact, bool Entry, bool Writable);

/// <summary>One kind of value of a variant field (a template's <c>components[lifeTime]</c>), with its own fields, their paths
/// from the view's root (<c>"components[lifeTime].lifeTime"</c>). Since 0.2.0-dev.32.</summary>
[Experimental("KILNX031")]
public sealed class RegistryViewKind
{
    internal RegistryViewKind(string view, string field, string name, IReadOnlyList<RegistryViewField> fields) =>
        (View, Field, Name, Fields) = (view, field, name, fields);

    /// <summary>The view's name.</summary>
    public string View { get; }

    /// <summary>The variant field's path (<c>"components"</c>).</summary>
    public string Field { get; }

    /// <summary>The kind's Kiln name (<c>"lifeTime"</c>).</summary>
    public string Name { get; }

    /// <summary>The kind's fields on this game build, their paths from the view's root.</summary>
    public IReadOnlyList<RegistryViewField> Fields { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{View}.{Field}[{Name}]";
}

/// <summary>Every field of one entry as copied values, and the fields it refused with their reasons.</summary>
/// <param name="View">The view's name.</param>
/// <param name="Id">The entry.</param>
/// <param name="Fields">Kiln path to value (a list's element fields inside the list's value).</param>
/// <param name="Refused">Kiln path to the reason that field did not read for this entry.</param>
[Experimental("KILNX031")]
public sealed record RegistryViewSnapshot(string View, RegistryId Id, IReadOnlyDictionary<string, JsonNode?> Fields,
    IReadOnlyDictionary<string, string> Refused)
{
    /// <summary>The name players see for the entry, never null or empty: the same as <see cref="RegistryViewEntry.DisplayName"/>
    /// of <see cref="View"/>'s entry <see cref="Id"/>. Since 0.2.0-dev.32.</summary>
    /// <remarks>Any thread; never waits. Worked out when read (it is no field of the record: equality is as before).</remarks>
    public string DisplayName => RegistryDisplayNames.Of(View, Id).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from. Since 0.2.0-dev.32.</summary>
    public DisplayNameSource DisplayNameSource => RegistryDisplayNames.Of(View, Id).Source;
}

/// <summary>The views of the running game: every registry (stable) and every other resource type (advanced), under Kiln
/// names. Read-only; any thread (advanced reads wait for a data-pack application in progress: keep them off hot paths). The
/// first calls are slow (an advanced view's first call lists its entries; a Snapshot decodes every list; a stable view's first read
/// waits for the registry's values, which a mod referencing RegistryViews has prepared while the game loads): make them off the
/// game's thread. A call holds back no other. Since
/// 0.2.0-dev.32.</summary>
/// <remarks>
/// <para>Two tiers (<see cref="RegistryViewTier"/>): a <i>stable</i> view is one of Kiln's registries, mapped and proven per game
/// build; an <i>advanced</i> view is any other resource type of the running game (quests, NPC dialogs, materials, UI data), under
/// Kiln names that follow the game's reflection and are verified per build. A field that a registry covers names the stable way
/// to the same data (<see cref="RegistryViewField.CoveredBy"/>). To change data, use <see cref="Registry"/>: views never write; an
/// edit by a view's path (<see cref="RegistryStage.View"/>) is the registry edit of the field that covers it.</para>
/// <para>Availability: the views open once the game's resources are loaded. Before that, every call throws
/// <see cref="KilnUnavailableException"/> with the reason; ask <see cref="Available"/> first, or catch it and try again later.</para>
/// <para>Reads: a field that cannot be read for one entry says so for that entry only (<see cref="RegistryView.TryRead"/>,
/// <see cref="RegistryViewSnapshot.Refused"/>); the other entries and fields are not affected.</para>
/// </remarks>
/// <example><code>
/// if (RegistryViews.Available &amp;&amp; RegistryViews.Find("quest") is { } quests)
///     foreach (RegistryId id in quests.Select("game:quest_*"))
///         if (quests.TryRead(id, "xpReward", out var xp, out var why)) Log.Info($"{id}: {xp}");
///         else Log.Info($"{id}: {why}");
/// </code></example>
/// <seealso cref="RegistryView"/>
/// <seealso cref="Registry"/>
/// <seealso href="https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/registries/views.md">Registry views</seealso>
[Experimental("KILNX031")]
public static class RegistryViews
{
    /// <summary>The native service and capability row (<c>kiln.registry.view</c>).</summary>
    public const string Service = "kiln.registry.view";

    /// <summary>Kiln serves the views here (they open once the game's resources are loaded: before that, calls throw
    /// <see cref="KilnUnavailableException"/> with the reason).</summary>
    [AnyThread, CapabilityGuard(Service)]
    public static bool Available => Backend() is not null;

    /// <summary>Every view, stable ones first.</summary>
    /// <exception cref="KilnUnavailableException">There are none yet (the game's resources are not loaded), or Kiln serves no views here.</exception>
    /// <example><code>
    /// foreach (RegistryView v in RegistryViews.All) Log.Info($"{v.Name}: {v.Tier}");
    /// </code></example>
    [AnyThread, RequiresCapability(Service)]
    public static IReadOnlyList<RegistryView> All
    {
        get
        {
            var json = Call(b => b.Views(out var text) is var rc ? (rc, text) : default, "views");
            var views = new List<RegistryView>();
            foreach (var v in (JsonArray?)json["views"] ?? [])
                views.Add(new(v!["name"]!.GetValue<string>(), v["tier"]!.GetValue<string>() == "stable" ? RegistryViewTier.Stable : RegistryViewTier.Advanced));
            return views;
        }
    }

    /// <summary>The view whose entries are a registry's entries (the impacts, creatures and storage registries: <c>template</c>),
    /// and that registry entry in it: every member of the game's data behind the entry, read-only (a template's components through
    /// kinds: <c>"components[lifeTime].lifeTime"</c>). Nothing is read until a field is. The generated <c>Template</c> property
    /// of those registries' entries is this. Since 0.2.0-dev.32.</summary>
    /// <param name="registry">The registry's name (<c>"impacts"</c>).</param>
    /// <param name="id">The entry's Kiln id: a template's id is the same in the registry and in the view (both name templates by
    /// one rule). A registry whose ids follow a rule of its own (items, abilities) has no view whose entries are its own.</param>
    /// <returns>The entry of the view.</returns>
    /// <exception cref="KilnUnavailableException">Kiln serves no views here yet, or no view has the registry's entries on this build.</exception>
    [AnyThread, RequiresCapability(Service)]
    public static RegistryViewEntry EntryOf(string registry, RegistryId id)
    {
        ArgumentException.ThrowIfNullOrEmpty(registry);
        if (id.Value is null) throw new ArgumentException("an empty registry id", nameof(id));
        var (views, entryViews) = Catalog();
        if (entryViews.TryGetValue(registry, out var name) && views.TryGetValue(name, out var view)) return view[id];
        throw new KilnUnavailableException(Service, $"{registry}: no view has its entries on this game build");
    }

    /// <summary>A view by its name (<c>"items"</c>, <c>"quest"</c>); null when this game build has none.</summary>
    /// <param name="name">The view's Kiln name, as <see cref="RegistryView.Name"/>.</param>
    /// <returns>The view, or null.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="KilnUnavailableException">Kiln serves no views here yet (see <see cref="All"/>).</exception>
    [AnyThread, RequiresCapability(Service)]
    public static RegistryView? Find(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return Catalog().Views.TryGetValue(name, out var view) ? view : null;
    }

    // review of J1d: the catalog's views by name, read once per backend: the catalog never changes while the process runs, and
    // Find runs once per edit through a view (RegistryStage.View's Set and Target), per Template (EntryOf) and per read of a
    // found view, often on the tick, so each call read and parsed every view's row; a view found again is the same object, its
    // fields and kinds asked once
    private static readonly object CatalogGate = new();
    private static (IBackend Backend, Dictionary<string, RegistryView> Views, Dictionary<string, string> EntryViews)? _catalog;
    private static (Dictionary<string, RegistryView> Views, Dictionary<string, string> EntryViews) Catalog()
    {
        var backend = Backend() ?? throw new KilnUnavailableException(Service, "Kiln serves no registry views here");
        lock (CatalogGate)  // one build: a call while the warm builds it waits for it
        {
            if (_catalog is { } known && ReferenceEquals(known.Backend, backend)) return (known.Views, known.EntryViews);
            var json = Call(b => b.Views(out var text) is var rc ? (rc, text) : default, "views");
            var views = new Dictionary<string, RegistryView>(StringComparer.Ordinal);
            var entryViews = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var v in (JsonArray?)json["views"] ?? [])
            {
                var name = v!["name"]!.GetValue<string>();
                views[name] = new(name, v["tier"]!.GetValue<string>() == "stable" ? RegistryViewTier.Stable : RegistryViewTier.Advanced);
                if (v["entryView"]?.GetValue<string>() is { Length: > 0 } entryView) entryViews[name] = entryView;
            }
            _catalog = (backend, views, entryViews);
            return (views, entryViews);
        }
    }

    // review of J1d: a start whose order names a mod that reads views (Kiln.Host sets RegistryRuntime.ViewReaders) warms the catalog
    // above on a pool thread at the registry's ready (the stage's end, where the native catalog is warmed on Kiln's worker), so the
    // first Find or edit through a view on the tick parses nothing; a call while it runs waits for it. Kiln.Registry subscribes when
    // it loads (RegistryViewsWarm), and warms at once when it loads after that start's ready.
    internal static void WarmCatalog()
    {
        try { if (Backend() is not null) Catalog(); }
        catch (Exception) { /* not open yet, or refused: the first call reads it and says why */ }
    }

    // ---- the native table, or a test's

    internal interface IBackend
    {
        int Views(out string text);
        int Fields(string view, out string text);
        int Read(string view, string id, string field, out string text);
        int Select(string view, string selector, out string text);
        int Entry(string view, string id, out string text);
        // dev.32 J1d (the table's tail): a kind's fields; a table without it refuses
        int KindFields(string view, string kind, out string text)
        {
            text = "this Kiln's kiln.registry.view lists no kinds of value (it is older than 0.2.0-dev.32)";
            return Unavailable;
        }
    }

    /// <summary>A test's backend instead of the native table (null: the native one).</summary>
    internal static IBackend? Override;

    internal static IBackend? Backend() => Override ?? NativeBackend.Instance;

    internal const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3;

    internal static JsonNode Call(Func<IBackend, (int Rc, string Text)> call, string what)
    {
        var backend = Backend() ?? throw new KilnUnavailableException(Service, "Kiln serves no registry views here");
        var (rc, text) = call(backend);
        return rc switch
        {
            Ok => JsonNode.Parse(text) ?? throw new InvalidOperationException($"registry view: no answer to {what}"),
            NotFound => throw new KeyNotFoundException(text),
            InvalidArgument => throw new ArgumentException(text),
            _ => throw new KilnUnavailableException(Service, text),
        };
    }

    private sealed unsafe class NativeBackend : IBackend
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Table
        {
            public ServiceHeader Header;
            public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> Views;
            public delegate* unmanaged[Cdecl]<NativeStr, byte*, nuint, nuint*, int> Fields;
            public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, NativeStr, byte*, nuint, nuint*, int> Read;
            public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, nuint, nuint*, int> Select;
            public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, nuint, nuint*, int> Entry;
            public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, nuint, nuint*, int> KindFields;  // dev.32 J1d: header.size >= 56
        }
        private const uint V1Size = 48;  // a dev.32 beta table: no KindFields

        private static readonly object Gate = new();
        private static NativeBackend? _instance;
        private readonly Table* _t;
        private NativeBackend(Table* t) => _t = t;

        internal static NativeBackend? Instance
        {
            get
            {
                if (_instance is not null) return _instance;
                lock (Gate)
                {
                    if (_instance is not null) return _instance;
                    var t = (Table*)Kiln.Backend.Current.Service(Service, 1);
                    if (t == null || t->Header.Size < V1Size || t->Entry == null) return null;
                    return _instance = new NativeBackend(t);
                }
            }
        }

        // The answer and, on a refusal, its reason: both are copied text that may need a second, larger call.
        private static int Text(Func<nint, nuint, nint, int> call, out string text)
        {
            var buf = new byte[4096];
            while (true)
            {
                nuint len = 0;
                int rc;
                fixed (byte* b = buf) rc = call((nint)b, (nuint)buf.Length, (nint)(&len));
                if ((int)len < buf.Length)
                {
                    text = Encoding.UTF8.GetString(buf, 0, (int)len);
                    return rc;
                }
                buf = new byte[(int)len + 1024];
            }
        }

        private static int With(string a, Func<NativeStr, int> call)
        {
            var bytes = Encoding.UTF8.GetBytes(a);
            fixed (byte* p = bytes) return call(new NativeStr { Ptr = p, Len = (nuint)bytes.Length });
        }

        public int Views(out string text) => Text((b, c, l) => _t->Views((byte*)b, c, (nuint*)l), out text);
        public int Fields(string view, out string text)
        {
            string result = "";
            var rc = With(view, v => Text((b, c, l) => _t->Fields(v, (byte*)b, c, (nuint*)l), out result));
            text = result;
            return rc;
        }
        public int Read(string view, string id, string field, out string text)
        {
            string result = "";
            var rc = With(view, v => With(id, i => With(field, f => Text((b, c, l) => _t->Read(v, i, f, (byte*)b, c, (nuint*)l), out result))));
            text = result;
            return rc;
        }
        public int Select(string view, string selector, out string text)
        {
            string result = "";
            var rc = With(view, v => With(selector, s => Text((b, c, l) => _t->Select(v, s, (byte*)b, c, (nuint*)l), out result)));
            text = result;
            return rc;
        }
        public int Entry(string view, string id, out string text)
        {
            string result = "";
            var rc = With(view, v => With(id, i => Text((b, c, l) => _t->Entry(v, i, (byte*)b, c, (nuint*)l), out result)));
            text = result;
            return rc;
        }
        public int KindFields(string view, string kind, out string text)
        {
            if (_t->Header.Size < (uint)sizeof(Table) || _t->KindFields == null)
            {
                text = "this Kiln's kiln.registry.view lists no kinds of value (it is older than 0.2.0-dev.32)";
                return Unavailable;
            }
            string result = "";
            var rc = With(view, v => With(kind, k => Text((b, c, l) => _t->KindFields(v, k, (byte*)b, c, (nuint*)l), out result)));
            text = result;
            return rc;
        }
    }
}

/// <summary>One view: a registry (<see cref="RegistryViewTier.Stable"/>) or another resource type of the game
/// (<see cref="RegistryViewTier.Advanced"/>). Holds no native state: every read asks Kiln again.</summary>
[Experimental("KILNX031")]
public sealed class RegistryView
{
    private IReadOnlyList<RegistryViewField>? _fields;
    internal RegistryView(string name, RegistryViewTier tier) => (Name, Tier) = (name, tier);

    /// <summary>The view's Kiln name.</summary>
    public string Name { get; }

    /// <summary>Its tier.</summary>
    public RegistryViewTier Tier { get; }

    /// <summary>The view's name as words (<c>terrainMaterials</c> is "Terrain Materials", <c>npcDialog</c> "Npc Dialog"), never
    /// null or empty: a view names a kind of game data, which has no name for players. Since 0.2.0-dev.32.</summary>
    public string DisplayName => DisplayNames.FromKilnName(Name);

    /// <summary>Where <see cref="DisplayName"/> comes from: always <see cref="DisplayNameSource.Derived"/> (made from the
    /// view's Kiln name). Since 0.2.0-dev.32.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNameSource.Derived;

    /// <summary>Its fields on this game build (asked once, then kept: a build's types do not change while it runs).</summary>
    [AnyThread, RequiresCapability(RegistryViews.Service)]
    public IReadOnlyList<RegistryViewField> Fields => _fields ??= LoadFields();

    /// <summary>A field by its Kiln path (an index reads as the list's row); null when the view has none.</summary>
    /// <param name="path">The field's Kiln path (<c>"xpReward"</c>, <c>"rewardItems[2].count"</c>).</param>
    /// <returns>The field's description (type, element, values, whether it reads on this build), or null.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null or empty.</exception>
    /// <exception cref="KilnUnavailableException">Kiln serves no views here yet.</exception>
    [AnyThread, RequiresCapability(RegistryViews.Service)]
    public RegistryViewField? Field(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var generic = KindGeneric(path);
        // dev.32 J1d: a path through a kind is a row of that kind's fields ("components[lifeTime].lifeTime"); a path that ends at
        // a kind ("components[lifeTime]") is no field (Kind(path) gives it)
        if (LastKind(generic) is { } at)
        {
            var close = generic.IndexOf(']', at);
            if (close == generic.Length - 1) return null;
            var kind = Kind(generic[..(close + 1)]);
            var row = kind?.Fields.FirstOrDefault(f => f.Path == generic);
            if (row is null && generic.EndsWith("[]", StringComparison.Ordinal))
                row = kind?.Fields.FirstOrDefault(f => f.Path == generic[..^2] && f.Type == RegistryViewFieldType.List);
            return row;
        }
        var found = Fields.FirstOrDefault(f => f.Path == generic);
        if (found is null && generic.EndsWith("[]", StringComparison.Ordinal))
            found = Fields.FirstOrDefault(f => f.Path == generic[..^2] && f.Type == RegistryViewFieldType.List);
        return found;
    }

    /// <summary>One kind of value of a variant field, with its fields: <c>Kind("components[lifeTime]")</c>, a kind of a variant
    /// inside a kind <c>Kind("components[colliderResourceComponent].colliders[].dataArray[sphereColliderData]")</c>. Asked once
    /// per kind, then kept. Null when the field holds no such kind on this build (<see cref="RegistryViewField.KindsRefused"/>
    /// may say why). Since 0.2.0-dev.32.</summary>
    /// <param name="kind">The variant field's path and the kind's Kiln name in brackets.</param>
    /// <returns>The kind, or null.</returns>
    /// <exception cref="ArgumentException"><paramref name="kind"/> is empty or names no kind (<c>"&lt;field&gt;[&lt;kind&gt;]"</c>).</exception>
    /// <exception cref="KilnUnavailableException">Kiln serves no views here yet.</exception>
    /// <example><code>
    /// RegistryViewKind? life = RegistryViews.Find("template")!.Kind("components[lifeTime]");
    /// foreach (var f in life?.Fields ?? []) Log.Info($"{f.Path}: {f.Type}, covered by {f.CoveredBy}");
    /// </code></example>
    [AnyThread, RequiresCapability(RegistryViews.Service)]
    public RegistryViewKind? Kind(string kind)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        var generic = KindGeneric(kind);
        lock (_kinds)
            if (_kinds.TryGetValue(generic, out var known)) return known;
        var backend = RegistryViews.Backend() ?? throw new KilnUnavailableException(RegistryViews.Service, "Kiln serves no registry views here");
        var rc = backend.KindFields(Name, generic, out var text);
        if (rc == RegistryViews.InvalidArgument) throw new ArgumentException(text, nameof(kind));
        if (rc == RegistryViews.NotFound) return null;
        if (rc != RegistryViews.Ok) throw new KilnUnavailableException(RegistryViews.Service, text);
        var json = JsonNode.Parse(text) ?? throw new InvalidOperationException("registry view: no answer to kind fields");
        var made = new RegistryViewKind(Name, json["field"]?.GetValue<string>() ?? "", json["kind"]?.GetValue<string>() ?? "", ParseFields(json));
        lock (_kinds) _kinds[generic] = made;
        return made;
    }

    private readonly Dictionary<string, RegistryViewKind> _kinds = new(StringComparer.Ordinal);

    // "components[lifeTime#1].dataStorage[2]" -> "components[lifeTime].dataStorage[]": an index is "[]", a kind keeps its name
    internal static string KindGeneric(string path)
    {
        var sb = new StringBuilder(path.Length);
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] != '[') { sb.Append(path[i]); continue; }
            int end = path.IndexOf(']', i);
            if (end < 0) { sb.Append(path, i, path.Length - i); break; }
            var inner = path[(i + 1)..end];
            if (inner.Length > 0 && !char.IsAsciiDigit(inner[0]))
            {
                int hash = inner.IndexOf('#');
                sb.Append('[').Append(hash < 0 ? inner : inner[..hash]).Append(']');
            }
            else sb.Append("[]");
            i = end;
        }
        return sb.ToString();
    }

    // the '[' of the last kind selector in a generic path; null when it names no kind
    internal static int? LastKind(string generic)
    {
        int? last = null;
        for (int i = 0; i < generic.Length; i++)
            if (generic[i] == '[' && i + 1 < generic.Length && generic[i + 1] != ']' && generic.IndexOf(']', i) > 0) last = i;
        return last;
    }

    /// <summary>The ids a selector names, in the view's order: an id, a case-insensitive glob over ids
    /// (<c>"game:quest_*"</c>, <c>"*"</c>), or an entry's debug name (a stable view reads it as a registry edit does:
    /// <c>"Material_T1_Wood_Logs"</c> is <c>game:material_t1_wood_logs</c>). A resource in several parts (the world scene's
    /// chunks) is one entry per part: part 0 has the resource's id, part k <c>"&lt;id&gt;.p&lt;k&gt;"</c>, and a debug name names
    /// part 0 (since 0.2.0-dev.32). On an advanced view, <c>"guid:&lt;GUID&gt;"</c> selects the entry of the resource with that
    /// GUID (<c>"guid:" + spawned.Template</c>: the Kiln id of a GUID a live API gave you; part 0 first for a resource in parts;
    /// since 0.2.0-dev.32). The first call on an advanced view lists its
    /// entries, a stable view's first call prepares the registry's values: make it off the game's thread.</summary>
    /// <param name="selector">An id, a glob (<c>"game:quest_*"</c>, <c>"*"</c> for every entry), an entry's debug name, or
    /// <c>"guid:&lt;GUID&gt;"</c> (an advanced view).</param>
    /// <returns>The matching ids, in the view's order; empty when nothing matches.</returns>
    /// <exception cref="ArgumentException"><paramref name="selector"/> is null or empty, or not a valid selector.</exception>
    /// <exception cref="KilnUnavailableException">Kiln serves no views here yet.</exception>
    /// <example><code>
    /// IReadOnlyList&lt;RegistryId&gt; woods = RegistryViews.Find("items")!.Select("game:material_t1_wood_*");
    /// </code></example>
    [AnyThread, RequiresCapability(RegistryViews.Service)]
    public IReadOnlyList<RegistryId> Select(string selector = "*")
    {
        ArgumentException.ThrowIfNullOrEmpty(selector);
        var json = RegistryViews.Call(b => (b.Select(Name, selector, out var text), text), "select");
        var ids = new List<RegistryId>();
        foreach (var id in json.AsArray())
            if (id is not null && RegistryId.TryParse(id.GetValue<string>(), out var parsed)) ids.Add(parsed);
        return ids;
    }

    /// <summary>An entry of this view by its id (nothing is read until a field is).</summary>
    /// <param name="id">The entry's Kiln id.</param>
    /// <exception cref="ArgumentException">The id is empty.</exception>
    public RegistryViewEntry this[RegistryId id] => id.Value is null ? throw new ArgumentException("an empty registry id", nameof(id)) : new(this, id);

    /// <summary>An entry of this view by its id's text.</summary>
    /// <param name="id">The entry's Kiln id, as text (<c>"game:quest_intro"</c>).</param>
    /// <exception cref="ArgumentException">The text is not a Kiln id.</exception>
    public RegistryViewEntry this[string id] => this[new RegistryId(id)];

    /// <summary>One field of one entry as JSON (numbers, true/false, Kiln names, ids, text, lists). false and the reason in
    /// Kiln words when it does not read for this entry: the view, entry or field is not on this build, the member is of a
    /// kind the view cannot read, or this entry has no value of it. Other entries are not affected.</summary>
    /// <param name="id">The entry.</param>
    /// <param name="field">A Kiln path.</param>
    /// <param name="value">The field as JSON when it read; null otherwise (and null when the field's value is null: an id that names no entry).</param>
    /// <param name="reason">Why it did not read, in Kiln words; null when it did.</param>
    /// <returns>True when the field read.</returns>
    /// <exception cref="ArgumentException">The id is empty, <paramref name="field"/> is empty, or Kiln calls the path malformed.</exception>
    /// <exception cref="KilnUnavailableException">Kiln serves no views here yet.</exception>
    [AnyThread, RequiresCapability(RegistryViews.Service)]
    public bool TryRead(RegistryId id, string field, out JsonNode? value, [NotNullWhen(false)] out string? reason)
    {
        var rc = ReadCore(id, field, out value, out var why);
        reason = rc == RegistryViews.Ok ? null : why;
        return rc == RegistryViews.Ok;
    }

    internal int ReadCore(RegistryId id, string field, out JsonNode? value, out string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        if (id.Value is null) throw new ArgumentException("an empty registry id", nameof(id));
        var backend = RegistryViews.Backend() ?? throw new KilnUnavailableException(RegistryViews.Service, "Kiln serves no registry views here");
        var rc = backend.Read(Name, id.Value, field, out var text);
        value = null;
        reason = "";
        if (rc == RegistryViews.Ok)
        {
            value = JsonNode.Parse(text);
            return rc;
        }
        if (rc == RegistryViews.InvalidArgument) throw new ArgumentException(text, nameof(field));
        reason = text.Length != 0 ? text : $"{Name}[{id.Value}].{field} did not read";
        return rc;
    }

    /// <inheritdoc/>
    public override string ToString() => $"{Name} ({Tier})";

    private IReadOnlyList<RegistryViewField> LoadFields() => ParseFields(RegistryViews.Call(b => (b.Fields(Name, out var text), text), "fields"));

    private static IReadOnlyList<RegistryViewField> ParseFields(JsonNode json)
    {
        var list = new List<RegistryViewField>();
        foreach (var f in json["fields"]?.AsArray() ?? [])
        {
            if (f is null) continue;
            list.Add(new(f["path"]!.GetValue<string>(), Type(f["type"]?.GetValue<string>()),
                f["element"] is { } el ? Type(el.GetValue<string>()) : null,
                f["values"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? [], f["ref"]?.GetValue<string>(),
                f["readOnly"]?.GetValue<bool>() ?? true, State(f["state"]?.GetValue<string>()), f["reason"]?.GetValue<string>(),
                f["coveredBy"]?.GetValue<string>(), f["exact"]?.GetValue<bool>() ?? false)
            {
                // dev.32 J1d
                Kinds = f["kinds"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? [],
                KindsRefused = f["kindsRefused"]?.AsObject().ToDictionary(x => x.Key, x => x.Value?.GetValue<string>() ?? "", StringComparer.Ordinal)
                               ?? new Dictionary<string, string>(),
                Covers = f["covers"]?.AsArray().Where(c => c is not null).Select(c => new RegistryViewCover(c!["at"]!.GetValue<string>(),
                    c["by"]!.GetValue<string>(), c["exact"]?.GetValue<bool>() ?? false, c["entry"]?.GetValue<bool>() ?? false,
                    c["writable"]?.GetValue<bool>() ?? false)).ToArray() ?? [],
                Entry = f["entry"]?.GetValue<bool>() ?? false,
            });
        }
        return list;
    }

    private static RegistryViewFieldType Type(string? t) => t switch
    {
        "int" => RegistryViewFieldType.Int,
        "float" => RegistryViewFieldType.Float,
        "bool" => RegistryViewFieldType.Bool,
        "enum" => RegistryViewFieldType.Enum,
        "flags" => RegistryViewFieldType.Flags,
        "time" => RegistryViewFieldType.Time,
        "id" => RegistryViewFieldType.Id,
        "text" => RegistryViewFieldType.Text,
        "list" => RegistryViewFieldType.List,
        "struct" => RegistryViewFieldType.Struct,
        "variant" => RegistryViewFieldType.Variant,
        _ => RegistryViewFieldType.Unread,
    };

    private static RegistryViewFieldState State(string? s) => s switch
    {
        "readable" => RegistryViewFieldState.Readable,
        "removed" => RegistryViewFieldState.Removed,
        "mapped" => RegistryViewFieldState.Mapped,
        "unmapped" => RegistryViewFieldState.Unmapped,
        "unproven" => RegistryViewFieldState.Unproven,
        _ => RegistryViewFieldState.Unread,
    };
}

/// <summary>One entry of a view. Every read asks Kiln again (nothing is cached), so a value follows the game's data.</summary>
[Experimental("KILNX031")]
public sealed class RegistryViewEntry
{
    internal RegistryViewEntry(RegistryView view, RegistryId id) => (View, Id) = (view, id);

    /// <summary>The view.</summary>
    public RegistryView View { get; }

    /// <summary>The entry's Kiln id.</summary>
    public RegistryId Id { get; }

    /// <summary>The name players see for the entry, never null or empty (since 0.2.0-dev.32). A stable view's entry has its
    /// registry entry's name (<see cref="ItemEntry.DisplayName"/>, ...); an entry of the templates' view (<c>template</c>, the
    /// <c>Template</c> of a creatures, impacts, storage or spawns entry) its template's name (Kiln's catalog, else one made
    /// from its debug name); of the perk view, the perk's; any other advanced view's entry a name made from its id
    /// (<c>game:quest_intro_01</c> is "Quest Intro"). Reads no field: nothing is asked of the view.</summary>
    /// <remarks>Any thread; never waits and never throws.</remarks>
    public string DisplayName => RegistryDisplayNames.Of(View.Name, Id).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from. Since 0.2.0-dev.32.</summary>
    public DisplayNameSource DisplayNameSource => RegistryDisplayNames.Of(View.Name, Id).Source;

    /// <summary>One field, typed: <see cref="int"/>, <see cref="long"/>, <see cref="float"/>, <see cref="double"/>,
    /// <see cref="bool"/>, <see cref="string"/> (text, an enum's Kiln name, an id's text), <see cref="string"/>[] (flags, a list of
    /// names), <see cref="RegistryId"/>, <see cref="TimeSpan"/> (a time), <see cref="JsonNode"/> (anything, lists of structs).
    /// <see cref="KilnUnavailableException"/> with the reason when the field does not read for this entry;
    /// <see cref="KeyNotFoundException"/> when the view has no such entry or field on this build. An id that names no entry
    /// reads as null into a reference or nullable type (<c>RegistryId?</c>, <see cref="string"/>, <see cref="JsonNode"/>) and
    /// as <see cref="InvalidCastException"/> into a value type.</summary>
    /// <param name="field">A Kiln path (<c>"xpReward"</c>, <c>"rewardItems[0].count"</c>).</param>
    /// <typeparam name="T">The type to read the value as (see above).</typeparam>
    /// <returns>The field's value.</returns>
    /// <exception cref="KeyNotFoundException">The view has no such entry or field on this build.</exception>
    /// <exception cref="KilnUnavailableException">The field does not read for this entry (the message says why), or Kiln serves no views here.</exception>
    /// <exception cref="InvalidCastException">The value is not a <typeparamref name="T"/>.</exception>
    /// <example><code>
    /// int stack = RegistryViews.Find("items")!["game:material_t1_wood_logs"].Get&lt;int&gt;("maxStack");
    /// </code></example>
    [AnyThread, RequiresCapability(RegistryViews.Service)]
    public T Get<T>(string field)
    {
        var rc = View.ReadCore(Id, field, out var node, out var reason);
        if (rc == RegistryViews.NotFound) throw new KeyNotFoundException(reason);
        if (rc != RegistryViews.Ok) throw new KilnUnavailableException(RegistryViews.Service, reason);
        try
        {
            return Convert<T>(node);
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            throw new InvalidCastException($"{View.Name}[{Id.Value}].{field} is not a {typeof(T).Name}: {node?.ToJsonString() ?? "null"}", e);
        }
    }

    /// <summary>One field, typed as <see cref="Get{T}"/>; false and the reason when it does not read for this entry or does
    /// not convert to <typeparamref name="T"/>.</summary>
    /// <param name="field">A Kiln path.</param>
    /// <param name="value">The value.</param>
    /// <param name="reason">Why it did not read, in Kiln words.</param>
    /// <typeparam name="T">The type to read the value as (see <see cref="Get{T}"/>).</typeparam>
    /// <returns>True when the field read and converted.</returns>
    [AnyThread, RequiresCapability(RegistryViews.Service)]
    public bool TryGet<T>(string field, [MaybeNullWhen(false)] out T value, [NotNullWhen(false)] out string? reason)
    {
        value = default;
        if (!View.TryRead(Id, field, out var node, out reason)) return false;
        try
        {
            value = Convert<T>(node);
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or InvalidCastException or ArgumentException or OverflowException)
        {
            reason = $"{View.Name}[{Id.Value}].{field} is not a {typeof(T).Name}: {node?.ToJsonString() ?? "null"}";
            return false;
        }
    }

    /// <summary>Every field of the entry at once: the values that read and, per field, why the others did not.</summary>
    /// <returns>A copy: later changes in the game do not reach it.</returns>
    /// <exception cref="KeyNotFoundException">The view has no such entry on this build.</exception>
    /// <exception cref="KilnUnavailableException">Kiln serves no views here yet.</exception>
    /// <remarks>This decodes every field, lists included, so it is slow: keep it off the game's thread and off hot paths.</remarks>
    [AnyThread, RequiresCapability(RegistryViews.Service)]
    public RegistryViewSnapshot Snapshot()
    {
        var json = RegistryViews.Call(b => (b.Entry(View.Name, Id.Value, out var text), text), "entry");
        var fields = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (k, v) in json["fields"]?.AsObject() ?? []) fields[k] = v?.DeepClone();
        var refused = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in json["refused"]?.AsObject() ?? []) refused[k] = v?.GetValue<string>() ?? "";
        return new(View.Name, Id, fields, refused);
    }

    /// <inheritdoc/>
    public override string ToString() => $"{View.Name}[{Id.Value}]";

    private static T Convert<T>(JsonNode? node)
    {
        // JSON null (an id that names no entry): null for a reference or nullable type, a refusal for a value type
        if (node is null)
            return default(T) is null ? default! : throw new InvalidOperationException("no value");
        object? v = typeof(T) switch
        {
            var t when t == typeof(JsonNode) => node,
            var t when t == typeof(string) => node?.GetValue<string>(),
            var t when t == typeof(int) => checked((int)Whole(node)),
            var t when t == typeof(long) => Whole(node),
            var t when t == typeof(double) => node!.GetValue<double>(),
            var t when t == typeof(float) => (float)node!.GetValue<double>(),
            var t when t == typeof(bool) => node!.GetValue<bool>(),
            var t when t == typeof(TimeSpan) => TimeSpan.FromSeconds(node!.GetValue<double>()),
            var t when t == typeof(RegistryId) => new RegistryId(node!.GetValue<string>()),
            var t when t == typeof(RegistryId?) => node is null ? null : new RegistryId(node.GetValue<string>()),
            var t when t == typeof(string[]) => node!.AsArray().Select(x => x!.GetValue<string>()).ToArray(),
            _ => throw new InvalidCastException($"a registry view gives no {typeof(T).Name}"),
        };
        return (T)v!;
    }

    private static long Whole(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<long>(out var whole)) return whole;
        var d = node!.GetValue<double>();
        if (d != Math.Floor(d) || double.IsInfinity(d)) throw new FormatException("not a whole number");
        return checked((long)d);
    }
}

/// <summary>review of J1d: warms <see cref="RegistryViews"/>' catalog off the tick at the registry's ready when the order has a view
/// reader (<see cref="RegistryViews.WarmCatalog"/>).</summary>
internal static class RegistryViewsWarm
{
#pragma warning disable CA2255 // a service assembly subscribes itself when it loads, as Kiln.Gameplay does
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Subscribe()
    {
        RegistryRuntime.Ready += (phase, _, _) => Ask(phase);
        if (RegistryRuntime.LastReady is { } ready) Ask(ready.Phase);
    }
#pragma warning restore CA2255

    private static void Ask(RegistryReadyPhase phase)
    {
        if (phase == RegistryReadyPhase.Start && RegistryRuntime.ViewReaders)
            ThreadPool.UnsafeQueueUserWorkItem(static _ => RegistryViews.WarmCatalog(), null);
    }
}
