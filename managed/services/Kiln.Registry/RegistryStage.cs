// SPDX-License-Identifier: MIT
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Kiln.Registry;

/// <summary>
/// Typed access to Kiln's registries: the game's data (items, recipes, loot, creatures, perks, skills, ...) as typed entries over
/// Kiln-owned ids and field names, never the game's own names. A mod edits them from <see cref="Mod.OnRegistry"/> (a callback's
/// stage, <see cref="For"/>), from a live <see cref="Change"/>, reads them with <see cref="Read"/>, or authors its WorldLoad edits
/// again when its settings change (<see cref="Reauthor"/>).
/// </summary>
/// <remarks>
/// <para>The contexts are supplied by Kiln (<see cref="RegistryContext"/>, a parameter of <see cref="Mod.OnRegistry"/>); a mod
/// never constructs one. Get the typed stage of one with <see cref="For"/>. An edit is buffered while the callback runs and
/// submitted only if it returns; a callback that throws submits nothing. Never keep a context, an entry or a list after the
/// callback returns: they expire, and using one then throws <see cref="RegistryContextException"/>.</para>
/// <para>Entry points: a mod declares the points it authors at with <see cref="RegistryEntryPointsAttribute"/>:
/// <see cref="RegistryEntryPoint.GameStart"/> (the default; the only point that can add entries and change restart fields),
/// <see cref="RegistryEntryPoint.ModLoad"/>, <see cref="RegistryEntryPoint.WorldLoad"/> (each new world; the point
/// <see cref="Reauthor"/> runs again) and <see cref="RegistryEntryPoint.HotReload"/>. Inside a point the edits run in three
/// passes shared by all mods, in order: Add, then Alter (ordinary assignments), then Final (explicit,
/// <see cref="RegistryStage.Final"/>). A field Kiln has not proven on this game build is refused per entry, with a reason in
/// <c>kiln.log</c> and <c>registry.json</c>; it never corrupts and never fails the other entries.</para>
/// <para>The name: since 0.2.0-dev.32 this class is <c>Registries</c>. Before it, <see cref="Registry"/>, which is also its
/// namespace's name, so code inside a <c>Kiln.*</c> namespace needed an alias; that name still works, with an obsolete
/// warning, and goes no earlier than 1.0.</para>
/// <para>Reading <see cref="GameFunctions"/> requires no experimental opt-in. Data registry APIs marked
/// <c>KILNX031</c> still require an opt-in. The registries' fields and ids are listed in
/// <c>docs/kiln/modding/registries</c>.</para>
/// </remarks>
/// <example><code>
/// [RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
/// public sealed class StackMod : Mod
/// {
///     public override void OnRegistry(RegistryContext context)
///     {
///         var registry = Registries.For(context);                                    // the typed stage of this callback
///         registry.Alter(stage => stage.Items["game:material_t1_wood_logs"].MaxStack = 500);
///         registry.Alter(stage =>
///         {
///             foreach (var recipe in stage.Recipes.Select()) recipe.Duration /= 2;   // every recipe crafts twice as fast
///         });
///     }
/// }
/// </code></example>
/// <seealso cref="RegistryStage"/>
/// <seealso cref="RegistrySchema"/>
/// <seealso href="https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/registries/README.md">Registries: the modder's guide</seealso>
public static partial class Registries
{
    /// <summary>The typed adapter of this callback. Retaining it or its entries does not extend the context's lifetime.</summary>
    /// <param name="context">The context Kiln gave the <see cref="Mod.OnRegistry"/> callback (or <see cref="Change"/> or
    /// <see cref="Read"/>).</param>
    /// <returns>The typed view of that callback: the same object for the same context.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="RegistryContextException">The callback has returned or the mod unloaded (the context expired).</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>kiln.registry</c> is off.</exception>
    [RegistryThreadOnly, RequiresCapability("kiln.registry")]
    [Experimental("KILNX031")]
    public static RegistryStage For(RegistryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Ensure();
        return (RegistryStage)(context.Adapter ??= new RegistryStage(context));
    }
}

/// <summary>A callback's stage: its typed entries, read as the pass sees the registries, and its buffered edits (the docs' word
/// for it; RegistryViews' read-only views are another thing). Nothing is submitted until the handler succeeds.
/// Ordinary assignments and Alter target the alter pass; Final is explicit. The host preserves all-mod pass ordering.</summary>
[Experimental("KILNX031"), RegistryThreadOnly]
public sealed class RegistryStage
{
    internal readonly RegistryContext Context;
    private readonly JsonArray _edits = [];
    private readonly Dictionary<(string Registry, string Id, string Field), JsonNode?> _view = new();
    private readonly Dictionary<(string Registry, string Id), (string Like, JsonObject Fields)> _added = new();
    // dev.32 api-shape: the elements this callback appended to a list of entries with fields (AppendNew), while no later list
    // operation named the list: their fields go in the append itself (a data pack's append gives the element whole), so they
    // compose by value with other mods' appends and removals, never as an index edit that another mod's append would shift
    // onto its own element; an element's identity (a drop entry's item, read-only once made) is given there. View element ->
    // the element of the recorded append (null: an entry being added, whose fields carry its whole list).
    private readonly Dictionary<JsonNode, JsonObject?> _pending = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(string Registry, string Id, string List), List<JsonNode>> _pendingOf = new();
    private RegistryPhase _target = RegistryPhase.Alter;
    private static readonly IReadOnlyDictionary<int, RegistryFieldSpec> Specs = RegistrySchema.Fields.ToDictionary(x => x.Id);
    internal RegistryStage(RegistryContext context) { Context = context; context.Capture = Capture; }

    /// <summary>Items, by Kiln id.</summary>
    public RegistryEntries<ItemEntry> Items { get { Context.Ensure(); return new(this, "items", static (id, cells) => new(id, cells)); } }
    /// <summary>Recipes, by Kiln id.</summary>
    public RegistryEntries<RecipeEntry> Recipes { get { Context.Ensure(); return new(this, "recipes", static (id, cells) => new(id, cells)); } }
    /// <summary>Item loot rules, by Kiln id.</summary>
    public RegistryEntries<ItemLootEntry> Loot { get { Context.Ensure(); return new(this, "loot", static (id, cells) => new(id, cells)); } }
    /// <summary>Drop tables, by Kiln id.</summary>
    public RegistryEntries<DropTableEntry> Drops { get { Context.Ensure(); return new(this, "drops", static (id, cells) => new(id, cells)); } }
    /// <summary>Creatures (enemies, wildlife, farm animals, villagers), by Kiln id: the id of the creature's template. An edit is
    /// global to the creature kind; values copied at spawn reach creatures that spawn after it.</summary>
    public RegistryEntries<CreatureEntry> Creatures { get { Context.Ensure(); return new(this, "creatures", static (id, cells) => new(id, cells)); } }
    /// <summary>The enemies' arsenals (the attacks they choose from), by Kiln id. Enemies of one kind share an arsenal.</summary>
    public RegistryEntries<ArsenalEntry> Arsenals { get { Context.Ensure(); return new(this, "arsenals", static (id, cells) => new(id, cells)); } }
    /// <summary>Perks (what a perk on an item grants), by Kiln id: the ids <see cref="ItemEntry.Perks"/> holds.</summary>
    public RegistryEntries<PerkEntry> Perks { get { Context.Ensure(); return new(this, "perks", static (id, cells) => new(id, cells)); } }
    /// <summary>The skill tree's nodes, by Kiln id (game:skill_&lt;node id&gt;): their cost; levels, kind, class and the ability they
    /// unlock read-only. Nodes a mod adds through Kiln.Skills are not entries.</summary>
    public RegistryEntries<SkillNodeEntry> Skills { get { Context.Ensure(); return new(this, "skills", static (id, cells) => new(id, cells)); } }
    /// <summary>The game's lore notes, by Kiln id: replace a note's title and text with SetTexts. <see cref="LoreNotes"/> lists
    /// them with their titles and texts. Since 0.2.0-dev.33.30.</summary>
    public RegistryEntries<LoreEntry> Lore { get { Context.Ensure(); return new(this, "lore", static (id, cells) => new(id, cells)); } }
    /// <summary>Character knowledge rewards, by flag id. Skill-point amounts apply at the next game start.</summary>
    public RegistryEntries<KnowledgeRewardEntry> Knowledge { get { Context.Ensure(); return new(this, "knowledge", static (id, cells) => new(id, cells)); } }
    /// <summary>The crafting stations, by Kiln id (the id of the item that builds each one). Read-only; a recipe names its
    /// station (recipes.station).</summary>
    public RegistryEntries<StationEntry> Stations { get { Context.Ensure(); return new(this, "stations", static (id, cells) => new(id, cells)); } }
    /// <summary>What a base's containers give its crafting, by Kiln id (the template's id): which count as its crafting stock (at
    /// the next start), which take area deposits (at once); water sources read-only.</summary>
    public RegistryEntries<StorageEntry> Storage { get { Context.Ensure(); return new(this, "storage", static (id, cells) => new(id, cells)); } }
    /// <summary>Buffs and debuffs, by Kiln id (game:buff_&lt;32-bit id in hex&gt;): duration, what applying one again does, how strong
    /// one is (its magnitude) and how often it ticks.</summary>
    public RegistryEntries<BuffEntry> Buffs { get { Context.Ensure(); return new(this, "buffs", static (id, cells) => new(id, cells)); } }
    /// <summary>Abilities (the game's timed action sequences: casts, attacks, abilities), by Kiln id: their timing and length.</summary>
    public RegistryEntries<AbilityEntry> Abilities { get { Context.Ensure(); return new(this, "abilities", static (id, cells) => new(id, cells)); } }
    /// <summary>Impacts (projectiles and areas: what an ability or a creature spawns that hits or acts by itself), by Kiln id: the
    /// id of the impact's template. How long one lasts and how hard it pushes; an edit reaches impacts that spawn after it. A
    /// spell's speed is its item's (<see cref="ItemEntry.Launch"/>).</summary>
    public RegistryEntries<ImpactEntry> Impacts { get { Context.Ensure(); return new(this, "impacts", static (id, cells) => new(id, cells)); } }
    /// <summary>The game's building materials, by Kiln id (game:building_&lt;cell id - 128 in hex&gt;): what digging each one takes
    /// (hardness, health, the class of tool that breaks it best) and gives back. Restart fields: editable only at game start; a
    /// MaterialTweakBlock of the same field lies below.</summary>
    public RegistryEntries<BuildingMaterialEntry> Materials { get { Context.Ensure(); return new(this, "materials", static (id, cells) => new(id, cells)); } }
    /// <summary>The game's terrain materials (soil, stone, ores, sand), by Kiln id (game:terrain_&lt;cell id in hex&gt;): what digging
    /// each one takes and gives back. Restart fields: editable only at game start.</summary>
    public RegistryEntries<TerrainMaterialEntry> TerrainMaterials { get { Context.Ensure(); return new(this, "terrainMaterials", static (id, cells) => new(id, cells)); } }
    /// <summary>The game's natural spawners (the spawn points that bring enemies and wildlife near players), by Kiln id (the
    /// spawner template's id): how many each brings, how far, how often, how many may live at once. Read at each spawner's update.</summary>
    public RegistryEntries<SpawnerEntry> Spawns { get { Context.Ensure(); return new(this, "spawns", static (id, cells) => new(id, cells)); } }
    /// <summary>The player templates' movement values, by Kiln id (the template's id; every player's character is made from
    /// game:1_player): the step heights, the fall damage distances and the map's discovery range (read at use: editable live),
    /// and the slope angles (taken when a character is made: editable only at game start). Since 0.2.0-dev.32.1.</summary>
    public RegistryEntries<MovementEntry> Movement { get { Context.Ensure(); return new(this, "movement", static (id, cells) => new(id, cells)); } }
    /// <summary>How the map treats each kind of map marker on this player's game, by Kiln id (game:marker_&lt;the kind's 32-bit id in
    /// hex&gt;, never its place in the game's list): whether it offers the fast-travel action on it (presentation, not permission);
    /// client-authored. Restart fields: editable only at game start, applied on each player's own game, never sent or compared at the
    /// join (a dedicated server skips them). Since 0.2.0-dev.32.2.</summary>
    public RegistryEntries<MapMarkerLookEntry> MapMarkerLooks { get { Context.Ensure(); return new(this, "mapMarkerLooks", static (id, cells) => new(id, cells)); } }
    /// <summary>The singleton balance table. Its restart fields are editable only at game start.</summary>
    public BalanceEntry Balance { get { Context.Ensure(); return new(new("game:balance"), Cells("balance", "game:balance")); } }
    /// <summary>The world's build rules from its scene (no-build zones, the big dungeons' playable areas). Restart fields: editable
    /// only at game start.</summary>
    public WorldEntry World { get { Context.Ensure(); return new(new("game:world"), Cells("world", "game:world")); } }
    /// <summary>The bounds of the world's difficulty settings (each setting's lowest and highest value). Restart fields: editable only
    /// at game start.</summary>
    public DifficultyEntry Difficulty { get { Context.Ensure(); return new(new("game:difficulty"), Cells("difficulty", "game:difficulty")); } }
    /// <summary>The four named world-setting presets (game:default, game:relaxed, game:hard and game:survival), by Kiln id.
    /// Restart fields: editable only at game start. Only the server or hosting client needs the preset values; the game sends
    /// the chosen settings to joining clients. The difficulty menu has separate copies. Since 0.2.0-dev.32.2.</summary>
    public RegistryEntries<DifficultyPresetEntry> DifficultyPresets { get { Context.Ensure(); return new(this, "difficultyPresets", static (id, cells) => new(id, cells)); } }
    /// <summary>The world settings menu's slider steps on this player's game (game:difficulty_ui): the ordered numbers each difficulty
    /// slider offers, client-authored. Restart fields: editable only at game start, applied on each player's own game, never sent or
    /// compared at the join (a dedicated server skips them). Since 0.2.0-dev.32.2.</summary>
    public DifficultyUiEntry DifficultyUi { get { Context.Ensure(); return new(new("game:difficulty_ui"), Cells("difficultyUi", "game:difficulty_ui")); } }
    /// <summary>Volumetric fog on this client (game:fog). GameStart edits require a restart and exclude height fog.
    /// On qualified builds, WorldLoad and live edits wait for the primary renderer's next fog update. Without live support,
    /// ordinary edits require a restart and height edits are refused. A dedicated server skips fog. Since 0.2.0-dev.32.2.</summary>
    public FogEntry Fog { get { Context.Ensure(); return new(new("game:fog"), Cells("fog", "game:fog")); } }
    /// <summary>The map's zoom levels on this player's game (game:map_zoom): each level's scale, written in place; client-authored.
    /// Restart fields: editable only at game start, applied on each player's own game, never sent or compared at the join (a
    /// dedicated server skips them). Since 0.2.0-dev.32.2.</summary>
    public MapZoomEntry MapZoom { get { Context.Ensure(); return new(new("game:map_zoom"), Cells("mapZoom", "game:map_zoom")); } }
    /// <summary>The timing of the start-up logos and the main menu's fade-in on this player's game (game:intro), in seconds;
    /// client-authored. Restart fields: editable only at game start, applied on each player's own game, never sent or compared at
    /// the join (a dedicated server skips them). Since 0.2.0-dev.32.2.</summary>
    public IntroEntry Intro { get { Context.Ensure(); return new(new("game:intro"), Cells("intro", "game:intro")); } }
    /// <summary>Limits the game's code holds as fixed numbers (the most Flame Altars, the gifting distance): Kiln answers the game's
    /// check with them through hooks of its own. Restart fields: editable only at game start.</summary>
    public LimitsEntry Limits { get { Context.Ensure(); return new(new("game:limits"), Cells("limits", "game:limits")); } }
    /// <summary>The singleton world-wide loot rules (game:loot): the rarity weights of random rolls whose table sets none.</summary>
    public LootRulesEntry LootRules { get { Context.Ensure(); return new(new("game:loot"), Cells("lootRules", "game:loot")); } }
    /// <summary>Random loot tables, by Kiln id: game:labels_* (enemies and generic containers), game:world_* (chests placed
    /// in the world).</summary>
    public RegistryEntries<RandomLootEntry> RandomLoot { get { Context.Ensure(); return new(this, "randomLoot", static (id, cells) => new(id, cells)); } }
    /// <summary>Any registry of <see cref="RegistrySchema"/> by name (<c>"items"</c>, or one a later schema adds), its fields by Kiln
    /// path: the same edits as the typed properties above. <see cref="ArgumentException"/> when the schema has no such registry.
    /// Since 0.2.0-dev.32.</summary>
    /// <param name="registry">The registry's name (<see cref="RegistrySchema.Versions"/> lists them).</param>
    /// <returns>The registry's entries as <see cref="RegistryEntry"/>: look one up by its Kiln id, or <c>Select</c> a pattern.</returns>
    /// <exception cref="ArgumentException">The name is empty, or the schema has no such registry.</exception>
    /// <example><code>
    /// registry.Alter(stage =&gt; stage.Entries("perks")["game:perk_max_adder_health_t7"].Set("value", 150));
    /// </code></example>
    public RegistryEntries<RegistryEntry> Entries(string registry)
    {
        Context.Ensure(); ArgumentException.ThrowIfNullOrEmpty(registry);
        if (!RegistrySchema.Knows(registry)) throw new ArgumentException($"there is no registry {registry} in this Kiln's schema (nor one declared by that name)", nameof(registry));
        // a declared registry (G13) composes at the stage; after it, its live changes are Registries.ChangeDeclared's (Kiln holds its values)
        if (registry.Contains(':') && !Context.ReadOnly && Context.EntryPoint != RegistryEntryPoint.GameStart)
            throw new ArgumentException($"{registry} is a declared registry: OnRegistry edits it at GameStart; after the stage, Registries.ChangeDeclared changes it", nameof(registry));
        return new(this, registry, (id, cells) => new RegistryEntry(registry, id, cells));
    }
    /// <summary>Edits through a registry view, by its paths (<c>"components[lifeTime].lifeTime"</c> of a template): each edit is
    /// the registry edit of the field that covers that path (<see cref="RegistryViewField.CoveredBy"/>,
    /// <see cref="RegistryViewField.Covers"/>: <c>impacts.lifetime</c>), with this mod as its owner, as if made through
    /// <see cref="Entries"/>. A path no registry field covers one to one over the registry's own entries is read-only here
    /// (<see cref="ArgumentException"/> naming why). A stable view's paths are its registry's fields. Since 0.2.0-dev.32.</summary>
    /// <remarks>Views open after the registry stage, so an edit through a view works at <see cref="RegistryEntryPoint.WorldLoad"/>,
    /// <see cref="RegistryEntryPoint.HotReload"/>, <see cref="RegistryEntryPoint.ModLoad"/> after the stage and in
    /// <see cref="Registries.Change"/>, never inside <see cref="RegistryEntryPoint.GameStart"/>
    /// (<see cref="InvalidOperationException"/>): there, edit the covering registry field itself.</remarks>
    /// <param name="view">The view's name (<c>"template"</c>; <see cref="RegistryViews.Find"/>).</param>
    /// <returns>The view's entries, for edits.</returns>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    /// <example><code>
    /// Registries.Change(stage =&gt; stage.View("template")["game:projectile_player_staff_fireball_1"].Set("components[lifeTime].lifeTime", 2.5));
    /// </code></example>
    public RegistryViewEdits View(string view)
    {
        Context.Ensure(); ArgumentException.ThrowIfNullOrEmpty(view);
        return new(this, view);
    }
    /// <summary>Authors new entries in the add pass. Entry creation is GameStart-only; later native points report RestartRequired.</summary>
    public void Add(Action<RegistryStage> entries) { ArgumentNullException.ThrowIfNull(entries); In(RegistryPhase.Add, () => entries(this)); }
    /// <summary>Authors ordinary field edits, once in the alter pass.</summary>
    public void Alter(Action<RegistryStage> edits) { ArgumentNullException.ThrowIfNull(edits); In(RegistryPhase.Alter, () => edits(this)); }
    /// <summary>Authors final edits, once in the final automatic pass. Other mods' final edits are not in its read view.
    /// Inside Registries.Change this is an ordinary Alter edit in that single transaction, not a global Final pass.</summary>
    public void Final(Action<RegistryStage> edits) { ArgumentNullException.ThrowIfNull(edits); In(RegistryPhase.Final, () => edits(this)); }

    internal void In(RegistryPhase target, Action action)
    {
        Context.Ensure();
        if (Context.EntryPoint != RegistryEntryPoint.Manual && Context.Phase != target) return;
        var before = _target; _target = target;
        try { action(); } finally { _target = before; }
    }
    internal IRegistryCells Cells(string registry, string id) => new EntryCells(this, registry, id, _target);
    private bool Writable(RegistryPhase phase)
    {
        Context.Ensure();
        if (Context.ReadOnly) throw new RegistryContextException(RegistryContextError.ReadOnly, "this is a resolved read-only registry view");
        return Context.EntryPoint == RegistryEntryPoint.Manual || Context.Phase == phase;
    }
    private string? Capture()
    {
        Context.Ensure();
        Context.CapRefusal = null;
        if (_edits.Count == 0) return null;
        foreach (var (registry, count) in _counts)
            if (count > CapOf(registry))
            {
                Context.Owner.Log.Warn($"registry: {(Context.EntryPoint == RegistryEntryPoint.Manual ? "Registries.Change" : $"OnRegistry {Context.EntryPoint} {Context.Phase}")}: " +
                    $"{count} {registry} edits in one call, over its cap of " +
                    $"{CapOf(registry)} edits per call (RegistrySchema.EditsPerCall); Kiln refuses this call whole (registry.json), the other calls apply. " +
                    "Split the edits over the entry point's phases (Alter, Final) or over several calls.");
                // what Kiln's submit answers (ir.cpp refuse_over_cap), for TestKit's harness offline
                Context.CapRefusal ??= $"{registry}: {count} edits in one call, over this registry's cap of {CapOf(registry)} edits per call; " +
                    "the call is refused whole and nothing of it was applied (split the edits over the entry point's phases or over several calls)";
            }
        return new JsonObject { ["ir"] = 1, ["mod"] = Context.ModId, ["stage"] = Context.Phase.ToString().ToLowerInvariant(),
            ["source"] = "managed:" + Context.Identity, ["edits"] = _edits.DeepClone() }.ToJsonString();
    }
    private JsonNode? Read(string registry, string id, string field)
    {
        Context.Ensure();
        var key = (registry, id, field);
        if (!_view.TryGetValue(key, out var value))
        {
            var source = _added.TryGetValue((registry, id), out var creation) ? creation.Like : id;
            _view[key] = value = source != id ? Read(registry, source, field)?.DeepClone() : JsonNode.Parse(Context.ReadValue(registry, source, field));
        }
        return value;
    }
    internal void AddEntry<T>(string registry, RegistryId id, RegistryId like, Func<RegistryId, IRegistryCells, T> create, Action<T> configure, JsonObject? given = null,
        RegistryTexts? texts = null)
    {
        Context.Ensure(); ArgumentNullException.ThrowIfNull(configure);
        if (id.Value is null || id.Mod != Context.ModId || id.Name.Contains('~')) throw new ArgumentException("a new entry uses the current mod's namespace and a fresh lower-case name", nameof(id));
        if (like.Value is null) throw new ArgumentException("like is a stable Kiln id", nameof(like));
        var add = new JsonObject { ["registry"] = registry, ["entry"] = "add", ["id"] = id.Value, ["like"] = like.Value };
        texts?.WriteTo(add, nameof(texts));  // 0.2.0-dev.32.37: its shown name and description (checked before configure runs)
        if (!Writable(RegistryPhase.Add)) return;
        var ancestor = like.Value;
        while (true)
        {
            if (ancestor == id.Value) throw new ArgumentException("a new entry's local clone chain is cyclic", nameof(like));
            if (!_added.TryGetValue((registry, ancestor), out var parent)) break;
            ancestor = parent.Like;
        }
        var key = (registry, id.Value);
        if (_added.ContainsKey(key)) throw new ArgumentException("this callback already added that entry id", nameof(id));
        // given (0.2.0-dev.32 G6): read-only fields an added entry is given at its add (an added recipe's station, an added station's
        // item, an added node's links): its definition, which its back-end takes; never an edit of an existing entry
        var fields = given?.DeepClone().AsObject() ?? new JsonObject(); _added.Add(key, (like.Value, fields));
        try
        {
            configure(create(id, new EntryCells(this, registry, id.Value, RegistryPhase.Add)));
            add["fields"] = fields;
            Record(add);
        }
        catch
        {
            _added.Remove(key);
            foreach (var cell in _view.Keys.Where(x => x.Registry == registry && x.Id == id.Value).ToArray()) _view.Remove(cell);
            throw;
        }
    }
    // 0.2.0-dev.32.37 (lane G): the shown texts of the entries a pattern selects (entries a mod added), in the alter or final pass
    internal void SetTexts(string registry, string pattern, RegistryTexts texts)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern); ArgumentNullException.ThrowIfNull(texts);
        var edit = new JsonObject { ["registry"] = registry, ["select"] = pattern };
        texts.WriteTo(edit, nameof(texts));
        if (!Writable(_target)) return;
        Record(edit);
    }
    // 0.2.0-dev.33.3 F: the shown texts of ONE entry by its exact id, opting in to a game entry ("gameTexts": true, ir.cpp)
    internal void SetTexts(string registry, RegistryId id, RegistryTexts texts)
    {
        if (id.Value is null) throw new ArgumentException("give an entry's id (RegistryId.Game(\"<name>\") or \"<mod>:<name>\")", nameof(id));
        if (!id.IsGame)
        {
            SetTexts(registry, id.Value, texts);
            return;
        }
        ArgumentNullException.ThrowIfNull(texts);
        var edit = new JsonObject { ["registry"] = registry, ["select"] = id.Value, ["gameTexts"] = true };
        texts.WriteTo(edit, nameof(texts));
        if (!Writable(_target)) return;
        Record(edit);
    }
    internal void RemoveEntry(string registry, string pattern)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        if (!Writable(_target)) return;
        Record(new JsonObject { ["registry"] = registry, ["entry"] = "remove", ["select"] = pattern });
    }
    // Each registry's cap of edits per call (RegistrySchema.EditsPerCall: the schema's editsPerCall, 4096 by default). An
    // edit past it is never thrown in the mod's code (owner 2026-11-26): the call keeps one edit past the cap, so Kiln refuses
    // the call whole at submit with the reason in registry.json, and its log line names the count; later ones are not kept.
    private void Record(JsonObject edit)
    {
        var registry = edit["registry"]?.GetValue<string>() ?? "";
        var count = _counts[registry] = _counts.GetValueOrDefault(registry) + 1;
        if (count > CapOf(registry) + 1) return;
        _edits.Add(edit);
    }
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private static int CapOf(string registry) => RegistrySchema.EditsPerCall.TryGetValue(registry, out var cap) ? cap : 4096;
    private static RegistryFieldSpec Spec(int id) => Specs.TryGetValue(id, out var field) ? field : DeclaredSchemas.ById(id) ?? throw new ArgumentException("unknown registry field id");
    private static JsonNode? Json(object? value) => value switch
    {
        null => null,
        RegistryId id => JsonValue.Create(id.Value),
        TimeSpan t => JsonValue.Create(t.TotalSeconds),
        IReadOnlyDictionary<string, object?> map => new JsonObject(map.Select(x => KeyValuePair.Create(x.Key, Json(x.Value)))),
        string text => JsonValue.Create(text),
        IEnumerable values => new JsonArray(values.Cast<object?>().Select(Json).ToArray()),
        _ => System.Text.Json.JsonSerializer.SerializeToNode(value),
    };
    // An element of a list of entries with fields as the IR takes it from C#: a struct inside the element nested
    // ({"count": {"min": 1}}), as the types and the docs show it; the stage's view keeps the live reads' flat dotted leaves.
    private static JsonNode? Nested(JsonNode? element)
    {
        if (element is not JsonObject flat) return element?.DeepClone();
        var o = new JsonObject();
        foreach (var (key, value) in flat)
        {
            var at = o;
            var parts = key.Split('.');
            for (var i = 0; i < parts.Length - 1; ++i)
                at = at[parts[i]] as JsonObject ?? (JsonObject)(at[parts[i]] = new JsonObject());
            at[parts[^1]] = value?.DeepClone();
        }
        return o;
    }
    private static JsonArray NestedList(IEnumerable<JsonNode?> elements) => new(elements.Select(Nested).ToArray());
    // A leaf of a nested element ("count.min" in {"count": {...}}).
    private static void SetNested(JsonObject element, string path, JsonNode? value)
    {
        var parts = path.Split('.');
        var at = element;
        for (var i = 0; i < parts.Length - 1; ++i)
            at = at[parts[i]] as JsonObject ?? (JsonObject)(at[parts[i]] = new JsonObject());
        at[parts[^1]] = value;
    }
    // A raw map's view (dev.32 R2d) as its configs: each key with its kind, its value in Kiln's shapes, an enum's names.
    internal static IReadOnlyList<RegistryRawValue> RawCells(JsonNode? node)
    {
        if (node is not JsonObject map) return [];
        var list = new List<RegistryRawValue>();
        foreach (var (text, cellNode) in map)
        {
            if (!RegistryRawMap.TryParseKey(text, out var key) || cellNode is not JsonObject cell) continue;
            var kind = (cell["kind"] as JsonValue)?.TryGetValue<string>(out var k) == true ? k : "";
            var rk = kind switch
            {
                "sint32" => RegistryRawKind.Sint32, "uint32" => RegistryRawKind.Uint32, "float" => RegistryRawKind.Float, "time" => RegistryRawKind.Time,
                "bool" => RegistryRawKind.Bool, "enum" => RegistryRawKind.Enum, "reference" => RegistryRawKind.Reference, "scaled" => RegistryRawKind.Scaled,
                _ => RegistryRawKind.Other,
            };
            var v = cell["value"] as JsonValue;
            double d = 0;
            bool number = v is not null && v.TryGetValue(out d);
            object? value = rk switch
            {
                RegistryRawKind.Sint32 or RegistryRawKind.Uint32 when number => (long)Math.Round(d),
                RegistryRawKind.Float when number => d,
                RegistryRawKind.Time when number => TimeSpan.FromSeconds(d),
                RegistryRawKind.Bool when v is not null && v.TryGetValue<bool>(out var b) => b,
                RegistryRawKind.Enum or RegistryRawKind.Reference when v is not null && v.TryGetValue<string>(out var s) => s,
                _ => cell["value"] is { } other ? (number ? (object)d : other.ToJsonString()) : null,
            };
            var names = cell["values"] is JsonArray a ? a.Select(x => x?.GetValue<string>() ?? "").ToArray() : Array.Empty<string>();
            var named = (cell["field"] as JsonValue)?.TryGetValue<string>(out var f) == true ? f : null;
            list.Add(new RegistryRawValue(key, rk, value, names, named));
        }
        list.Sort((x, y) => x.Key.CompareTo(y.Key));
        return list;
    }
    private static JsonNode? Leaf(JsonNode? node, string path)
    {
        if (node is JsonObject o && o.TryGetPropertyValue(path, out var exact)) return exact;
        foreach (var part in path.Split('.')) node = node is JsonObject obj ? obj[part] : null;
        return node;
    }
    private sealed class EntryCells(RegistryStage stage, string registry, string id, RegistryPhase phase) : IRegistryCells
    {
        private RegistryFieldSpec Field(int field)
        {
            stage.Context.Ensure();
            var spec = Spec(field);
            if (spec.Registry != registry) throw new ArgumentException("the field belongs to another registry");
            return spec;
        }
        private JsonNode? Value(RegistryFieldSpec spec, int index)
        {
            var bracket = spec.Path.IndexOf("[]", StringComparison.Ordinal);
            if (bracket >= 0)
            {
                if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
                var array = stage.Read(registry, id, spec.Path[..bracket]) as JsonArray;
                if (array is null || index >= array.Count) throw new ArgumentOutOfRangeException(nameof(index));
                return Leaf(array[index], spec.Path[(bracket + 3)..]);
            }
            var value = stage.Read(registry, id, spec.Path);
            return index < 0 ? value : value is JsonArray list && index < list.Count ? list[index] : throw new ArgumentOutOfRangeException(nameof(index));
        }
        public bool TryGet(int field, int index, out object? value)
        {
            var spec = Field(field); var node = Value(spec, index);
            if (node is null) { value = null; return false; }
            var type = spec.Type == RegistryFieldType.List && index >= 0 ? spec.Element : spec.Type;
            value = type switch
            {
                RegistryFieldType.Int => checked((long)Math.Round(double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture), MidpointRounding.AwayFromZero)),
                RegistryFieldType.Float => double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture),
                RegistryFieldType.Bool => node.GetValue<bool>(),
                RegistryFieldType.Time => TimeSpan.FromSeconds(double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture)),
                RegistryFieldType.Ref => new RegistryId(node.GetValue<string>()),
                RegistryFieldType.Enum => node.GetValue<string>(),
                RegistryFieldType.Flags => ((JsonArray)node).Select(x => x!.GetValue<string>()).ToArray(),
                _ => throw new InvalidOperationException("read a list through its typed elements"),
            };
            return true;
        }
        public void Set(int field, int index, object? value)
        {
            var spec = Field(field);
            var bracket = spec.Path.IndexOf("[]", StringComparison.Ordinal);
            // an element's identity (a drop entry's item) is read-only once the element is made: given on one this callback appended
            if (spec.ReadOnly && !(bracket >= 0 && Appended(spec, bracket, index))) throw new ArgumentException("the registry field is read-only");
            if (!stage.Writable(phase)) return;
            var node = Json(value);
            var path = spec.Path.Replace("[]", $"[{index}]", StringComparison.Ordinal);
            if (spec.Type == RegistryFieldType.List && index >= 0) path += $"[{index}]";
            // Validate the projected write before recording it: a caller may catch an invalid index and continue.
            JsonArray? list = null; JsonObject? obj = null;
            if (bracket >= 0)
            {
                list = stage.Read(registry, id, spec.Path[..bracket]) as JsonArray;
                if (list is null || index < 0 || index >= list.Count) throw new ArgumentOutOfRangeException(nameof(index));
                obj = list[index] as JsonObject ?? throw new ArgumentException("the list entry is not a struct");
            }
            else if (index >= 0)
            {
                list = stage.Read(registry, id, spec.Path) as JsonArray;
                if (list is null || index >= list.Count) throw new ArgumentOutOfRangeException(nameof(index));
            }
            var adding = stage._added.TryGetValue((registry, id), out var creation);
            var leaf = bracket >= 0 ? spec.Path[(bracket + 3)..] : "";
            // a leaf of an element this callback appended goes in that append (by value), not in an edit by index after it
            JsonObject? element = null;
            var appended = obj is not null && stage._pending.TryGetValue(obj, out element);
            if (appended && element is not null) SetNested(element, leaf, node?.DeepClone());
            if (!adding && !appended) stage.Record(new JsonObject { ["registry"] = registry, ["select"] = id, ["field"] = path, ["op"] = node?.DeepClone() });
            if (obj is not null) obj[leaf] = node;
            else if (list is not null) list[index] = node;
            else
            {
                stage._view[(registry, id, spec.Path)] = node;
                if (!adding) SyncKey(spec.Path, node);  // review of R2d: a raw map key that is this field's place reads it too
            }
            if (adding)
            {
                var root = bracket >= 0 ? spec.Path[..bracket] : spec.Path;
                var now = stage._view[(registry, id, root)];
                creation.Fields[root] = bracket >= 0 && now is JsonArray elements ? NestedList(elements) : now?.DeepClone();
            }
        }
        // Whether element `index` of the leaf's list is one this callback appended (and no later list operation named the list).
        private bool Appended(RegistryFieldSpec leaf, int bracket, int index)
            => index >= 0 && stage.Read(registry, id, leaf.Path[..bracket]) is JsonArray list && index < list.Count &&
               list[index] is { } element && stage._pending.ContainsKey(element);
        public int Count(int listField) => stage.Read(registry, id, Field(listField).Path) is JsonArray array ? array.Count : 0;
        // dev.32 R2d: a raw map's configs from the view ({"0x...": {"kind", "value", "values"}}), and one key's edit
        public IReadOnlyList<RegistryRawValue> MapCells(int mapField)
        {
            var spec = Field(mapField);
            if (spec.Type != RegistryFieldType.Map) throw new ArgumentException("the registry field is not a raw map");
            var node = stage.Read(registry, id, spec.Path);
            // review of R2d: a key that is a named field's place shows the value this callback holds for that field (its own edit)
            if (node is JsonObject map)
                foreach (var (_, cell) in map)
                    if (cell is JsonObject c && Named(c) is { } named && stage._view.TryGetValue((registry, id, named), out var held)) c["value"] = held?.DeepClone();
            return RawCells(node);
        }
        public void SetKey(int mapField, string key, object? value) => SetKeyAs(mapField, key, null, value);
        // a key's absolute edit, written in the edit as `written` when given (a mod attribute's key: SetModKey)
        private void SetKeyAs(int mapField, string key, string? written, object? value)
        {
            var spec = Field(mapField);
            if (spec.Type != RegistryFieldType.Map || spec.ReadOnly) throw new ArgumentException("the registry field is not a writable raw map");
            if (!RegistryRawMap.TryParseKey(key, out var k)) throw new ArgumentException("a raw map key is 0x and 8 hex digits", nameof(key));
            if (!stage.Writable(phase)) return;
            if (stage._added.ContainsKey((registry, id))) throw new ArgumentException("an entry this callback adds has no raw map of its own yet");
            var node = Json(value);
            key = RegistryRawMap.KeyText(k);
            stage.Record(new JsonObject { ["registry"] = registry, ["select"] = id, ["field"] = spec.Path + "." + (written ?? key), ["op"] = node?.DeepClone() });
            if (spec.AddsKeys && stage.Read(registry, id, spec.Path) is JsonObject adds && adds[key] is null)
                adds[key] = new JsonObject { ["kind"] = "float", ["value"] = node?.DeepClone() };  // attr-gear R2: the config this edit adds
            else if (stage.Read(registry, id, spec.Path) is JsonObject map && map[key] is JsonObject cell)
            {
                cell["value"] = node?.DeepClone();  // its own later reads
                // review of R2d: a key that is a named field's place on the entry (the read's "field") is that field: one value
                if (Named(cell) is { } named && RegistrySchema.Find(registry + "." + named) is { Type: not RegistryFieldType.Map })
                    stage._view[(registry, id, named)] = node?.DeepClone();
            }
        }
        // 0.2.0-dev.32.37 (lane modattr-equip): a relative edit of one key ({"add": amount}), composed as a data pack's: over the key's
        // value below (a game config's own; a mod attribute's bonus counts from 0); a key the entry lacks takes none (composition says so)
        public void AddKey(int mapField, string key, double amount) => AddKeyAs(mapField, key, null, amount);
        private void AddKeyAs(int mapField, string key, string? written, double amount)
        {
            var spec = Field(mapField);
            if (spec.Type != RegistryFieldType.Map || spec.ReadOnly) throw new ArgumentException("the registry field is not a writable raw map");
            if (!RegistryRawMap.TryParseKey(key, out var k)) throw new ArgumentException("a raw map key is 0x and 8 hex digits", nameof(key));
            if (!double.IsFinite(amount)) throw new ArgumentException("a registry number is finite", nameof(amount));
            if (!stage.Writable(phase)) return;
            if (stage._added.ContainsKey((registry, id))) throw new ArgumentException("an entry this callback adds has no raw map of its own yet");
            key = RegistryRawMap.KeyText(k);
            stage.Record(new JsonObject { ["registry"] = registry, ["select"] = id, ["field"] = spec.Path + "." + (written ?? key), ["op"] = new JsonObject { ["add"] = amount } });
            // its own later reads: the value this callback reads plus the amount (a key it has not read or set reads as before)
            if (stage.Read(registry, id, spec.Path) is JsonObject map)
            {
                if (map[key] is JsonObject cell && cell["value"] is JsonValue v && v.TryGetValue<double>(out var was)) cell["value"] = was + amount;
                else if (map[key] is null && spec.AddsKeys) map[key] = new JsonObject { ["kind"] = "float", ["value"] = amount };
            }
        }
        // review of lane modattr-equip: a mod attribute's bonus on an item, written by the attribute's key ("configs.mymod:echo"), read by
        // its id's place; only items.configs takes such a key (the native reader resolves it, and refuses one that is a game config's too)
        public void SetModKey(int mapField, string key, string modKey, double value, bool add)
        {
            var written = registry == "items" && Field(mapField).Path == "configs" ? modKey : null;
            if (add) AddKeyAs(mapField, key, written, value);
            else SetKeyAs(mapField, key, written, value);
        }
        // A named field's value as the cell of each raw map key that is its place on this entry (the read marks the cell "field"),
        // in the maps this callback has read, so it reads one value through both names (raw maps: dev.32 R2d, review); a map read
        // later takes it in MapCells. Never a read of its own: a map that is not available leaves the field's edit as it was.
        private void SyncKey(string named, JsonNode? node)
        {
            foreach (var f in RegistrySchema.Fields)
                if (f.Registry == registry && f.Type == RegistryFieldType.Map && stage._view.TryGetValue((registry, id, f.Path), out var m) && m is JsonObject map)
                    foreach (var (_, cell) in map)
                        if (cell is JsonObject c && Named(c) == named) c["value"] = node?.DeepClone();
        }
        private static string? Named(JsonObject cell) => (cell["field"] as JsonValue)?.TryGetValue<string>(out var n) == true ? n : null;
        public void ListOp(int listField, RegistryListOp op, IReadOnlyList<object?> values)
        {
            var spec = Field(listField);
            if (spec.ReadOnly) throw new ArgumentException("the registry field is read-only");
            if (!stage.Writable(phase)) return;
            var structs = spec.Element == RegistryFieldType.Struct;
            var json = values.Select(value => value is null && structs ? new JsonObject() : Json(value)).ToArray();
            var items = op == RegistryListOp.Clear ? null : structs ? NestedList(json) : new JsonArray(json.Select(x => x?.DeepClone()).ToArray());
            var payload = new JsonObject { [op.ToString().ToLowerInvariant()] = items is null ? JsonValue.Create(true) : items };
            var key = (registry, id, spec.Path);
            var old = stage.Read(registry, id, spec.Path) as JsonArray ?? [];
            // the elements stay the same nodes (an appended one is known by its node): taken out of the list before
            var kept = old.ToArray();
            old.Clear();
            var next = op switch
            {
                RegistryListOp.Clear => new JsonArray(),
                RegistryListOp.Replace => new JsonArray(json),
                RegistryListOp.Append => new JsonArray(kept.Concat(json).ToArray()),
                RegistryListOp.Remove => new JsonArray(kept.Where(x => !json.Any(v => JsonNode.DeepEquals(x, v))).ToArray()),
                _ => throw new ArgumentOutOfRangeException(nameof(op)),
            };
            // a later operation names the list's elements by value: the ones appended before it are made, their fields edited by index
            if (op != RegistryListOp.Append && stage._pendingOf.Remove(key, out var sealedNodes))
                foreach (var node in sealedNodes) stage._pending.Remove(node);
            var adding = stage._added.TryGetValue((registry, id), out var creation);
            if (adding) creation.Fields[spec.Path] = structs ? NestedList(next) : next.DeepClone();
            else stage.Record(new JsonObject { ["registry"] = registry, ["select"] = id, ["field"] = spec.Path, ["list"] = payload });
            if (op == RegistryListOp.Append && structs)
            {
                if (!stage._pendingOf.TryGetValue(key, out var mine)) stage._pendingOf[key] = mine = [];
                for (var i = 0; i < json.Length; ++i)
                {
                    stage._pending[json[i]!] = adding ? null : (JsonObject)items![i]!;
                    mine.Add(json[i]!);
                }
            }
            stage._view[key] = next;
        }
    }
}

/// <summary>A registry's typed entries. Selections use Kiln id patterns, never game reflection names.</summary>
[Experimental("KILNX031"), RegistryThreadOnly]
public sealed class RegistryEntries<T> where T : IRegistryEntry
{
    private readonly RegistryStage _stage;
    private readonly string _registry;
    private readonly Func<RegistryId, IRegistryCells, T> _create;
    internal RegistryEntries(RegistryStage stage, string registry, Func<RegistryId, IRegistryCells, T> create)
        => (_stage, _registry, _create) = (stage, registry, create);
    internal void AddLikeCore(RegistryId id, RegistryId like, Action<T> configure, JsonObject? given = null, RegistryTexts? texts = null) =>
        _stage.AddEntry(_registry, id, like, _create, configure, given, texts);
    internal void SetTextsCore(string pattern, RegistryTexts texts) => _stage.SetTexts(_registry, pattern, texts);
    internal void SetTextsCore(RegistryId id, RegistryTexts texts) => _stage.SetTexts(_registry, id, texts);
    internal void RemoveCore(string pattern) => _stage.RemoveEntry(_registry, pattern);
    /// <summary>One entry by its Kiln id.</summary>
    public T this[RegistryId id]
    {
        get
        {
            _stage.Context.Ensure();
            if (id.Value is null) throw new ArgumentException("an empty registry id", nameof(id));
            return _create(id, _stage.Cells(_registry, id.Value));
        }
    }
    /// <summary>One entry by its textual Kiln id.</summary>
    public T this[string id] => this[new RegistryId(id)];
    /// <summary>A copied selection, in native registry order.</summary>
    public IReadOnlyList<T> Select(string pattern = "*")
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern); _stage.Context.Ensure();
        return _stage.Context.SelectIds(_registry, pattern).Select(id => this[id]).ToArray();
    }
    /// <summary>Edits the selected entries in the alter pass.</summary>
    public void Alter(string pattern, Action<T> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        _stage.In(RegistryPhase.Alter, () => { foreach (var item in Select(pattern)) edit(item); });
    }
    /// <summary>Edits the selected entries in the final pass.</summary>
    public void Final(string pattern, Action<T> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        _stage.In(RegistryPhase.Final, () => { foreach (var item in Select(pattern)) edit(item); });
    }
}

/// <summary>A view's entries for edits (<see cref="RegistryStage.View"/>): every edit is a registry edit of the field that covers
/// the view's path. Since 0.2.0-dev.32.</summary>
[Experimental("KILNX031"), RegistryThreadOnly]
public sealed class RegistryViewEdits
{
    private readonly RegistryStage _stage;
    internal RegistryViewEdits(RegistryStage stage, string view) => (_stage, View) = (stage, view);

    /// <summary>The view's name.</summary>
    public string View { get; }

    /// <summary>One entry by its Kiln id (a template's id is its id in the impacts, creatures and storage registries too).</summary>
    /// <exception cref="ArgumentException">The id is empty.</exception>
    public RegistryViewEdit this[RegistryId id]
    {
        get
        {
            _stage.Context.Ensure();
            if (id.Value is null) throw new ArgumentException("an empty registry id", nameof(id));
            return new(_stage, View, id);
        }
    }

    /// <summary>One entry by its textual Kiln id.</summary>
    public RegistryViewEdit this[string id] => this[new RegistryId(id)];
}

/// <summary>One view entry for edits (<see cref="RegistryStage.View"/>). Since 0.2.0-dev.32.</summary>
[Experimental("KILNX031"), RegistryThreadOnly]
public sealed class RegistryViewEdit
{
    private readonly RegistryStage _stage;
    internal RegistryViewEdit(RegistryStage stage, string view, RegistryId id) => (_stage, View, Id) = (stage, view, id);

    /// <summary>The view's name.</summary>
    public string View { get; }

    /// <summary>The entry's Kiln id.</summary>
    public RegistryId Id { get; }

    /// <summary>The registry field an edit of <paramref name="path"/> makes for this entry (<c>"impacts.lifetime"</c>).</summary>
    /// <param name="path">A view path, with an index or a kind where it has them (<c>"components[level].dataStorage[0]"</c>).</param>
    /// <returns>The qualified registry field.</returns>
    /// <exception cref="ArgumentException">The view or the path is not on this build, or the path is read-only here (the message
    /// says why and which registry field to edit instead, if any).</exception>
    /// <exception cref="InvalidOperationException">Inside GameStart, or where Kiln serves no views (they open after the registry stage).</exception>
    public string Target(string path)
    {
        var (registry, field) = Resolve(path);
        return registry + "." + field;
    }

    /// <summary>Edits the registry field that covers <paramref name="path"/> for this entry: the same edit as
    /// <c>stage.Entries(registry)[id].Set(field, value)</c> (its value checked against that field's schema; a time takes a
    /// <see cref="TimeSpan"/> or seconds). Kiln refuses it per entry, with the reason in registry.json, where the registry has no
    /// such entry (a template without the component the registry needs).</summary>
    /// <param name="path">A view path (<c>"components[lifeTime].lifeTime"</c>).</param>
    /// <param name="value">The new value.</param>
    /// <exception cref="ArgumentException">See <see cref="Target"/>, or the value does not fit the registry field.</exception>
    /// <exception cref="InvalidOperationException">See <see cref="Target"/>.</exception>
    public void Set(string path, object? value)
    {
        var (registry, field) = Resolve(path);
        _stage.Entries(registry)[Id].Set(field, value);
    }

    /// <inheritdoc/>
    public override string ToString() => $"{View}[{Id.Value}]";

    private (string Registry, string Field) Resolve(string path)
    {
        _stage.Context.Ensure();
        ArgumentException.ThrowIfNullOrEmpty(path);
        var place = $"{View}[{Id.Value}].{path}";
        if (_stage.Context.EntryPoint == RegistryEntryPoint.GameStart)
            throw new InvalidOperationException($"{place}: an edit through a registry view does not work inside GameStart (views open after " +
                "the registry stage). Make it at WorldLoad, HotReload or in Registries.Change, or edit the registry field that covers it " +
                "(RegistryViewField.CoveredBy) here.");
        RegistryView view;
        try
        {
            view = RegistryViews.Find(View) ?? throw new ArgumentException($"there is no view {View} on this game build", nameof(path));
        }
        catch (KilnUnavailableException e)
        {
            throw new InvalidOperationException($"{place}: the registry views are not open here: {e.Message}", e);
        }
        if (view.Tier == RegistryViewTier.Stable) return (View, path);  // a registry's own fields
        var row = view.Field(path) ?? throw new ArgumentException($"{View} has no field {RegistryView.KindGeneric(path)} on this game build", nameof(path));
        var at = FirstOfKind(path);
        string? by = null;
        bool exact = false, entry = false, writable = false;
        if (row.CoveredBy is { } whole && at == row.Path)
            (by, exact, entry, writable) = (whole, row.Exact, row.Entry, !row.ReadOnly);
        else if (row.Covers.FirstOrDefault(c => c.At == at) is { } cover)
            (by, exact, entry, writable) = (cover.By, cover.Exact, cover.Entry, cover.Writable);
        if (by is null)
            throw new ArgumentException($"{View}.{at} is read-only: no registry field covers it (a member mods need to write becomes a registry field)", nameof(path));
        if (!writable)
            throw new ArgumentException($"{View}.{at} is read-only here: " + (!exact ? $"{by} covers it through a conversion (its own names, a formula): edit {by}"
                : !entry ? $"{by} covers it, over entries of its own: edit {by}" : $"{by} takes no edits"), nameof(path));
        var dot = by.IndexOf('.');
        return (by[..dot], by[(dot + 1)..]);
    }

    // "components[lifeTime#0].x" -> "components[lifeTime].x": the first of a kind is the selector without a number
    private static string FirstOfKind(string path) => path.Replace("#0]", "]", StringComparison.Ordinal);
}
