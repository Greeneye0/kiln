// SPDX-License-Identifier: MIT
// Variants: a base template plus per-creature overrides, spawned by code or applied to natural spawns (spawn rules).
// A variant's creatures keep the base template's GUID, so vanilla clients see them (with the base's name and look).
using System.Globalization;
using System.Numerics;

namespace Kiln;

/// <summary>A creature variant: a base template (a vanilla template or a kiln.content clone) and the overrides Kiln
/// applies to each of its creatures. Unset (null / empty) members keep the base template's values.</summary>
public sealed class CreatureVariant
{
    /// <summary>Unique id ("elite_vukah"); case-insensitive.</summary>
    public required string Id { get; init; }

    /// <summary>The base template: name, display name or GUID text.</summary>
    public required string Base { get; init; }

    /// <summary>A display name for logs and Kiln clients (vanilla clients show the base template's own name).</summary>
    public string? Name { get; init; }

    /// <summary>Level of each creature (<see cref="CreatureRef.Level"/>); null keeps the base template's.</summary>
    public int? Level { get; init; }

    /// <summary>Faction of each creature (<see cref="CreatureRef.Faction"/>); null keeps the base template's.</summary>
    public Faction? Faction { get; init; }

    /// <summary>Uniform scale (<see cref="CreatureRef.Scale"/>); null keeps the base template's.</summary>
    public float? Scale { get; init; }

    /// <summary>XP factor of a kill (<see cref="CreatureRef.XpFactor"/>); null keeps the base template's.</summary>
    public float? XpFactor { get; init; }

    /// <summary>Factor on all movement speeds (<see cref="CreatureRef.SpeedFactor"/>); null keeps them.</summary>
    public float? SpeedFactor { get; init; }

    /// <summary>Damage multiplier (<see cref="CreatureRef.DamageFactor"/>); null keeps the base template's.</summary>
    public float? DamageFactor { get; init; }

    /// <summary>Damage susceptibility per kind (<see cref="CreatureRef.Resistance"/>: 1 = normal, 0 = immune, 2 = double).
    /// Kinds not listed keep the base template's. Empty by default.</summary>
    public Dictionary<DamageKind, float> Resistances { get; init; } = [];

    /// <summary>The loot label collection its drops are rolled from (<see cref="CreatureRef.LootAccess.Labels"/>); null keeps the base template's.</summary>
    public Guid? LootLabels { get; init; }

    /// <summary>How many loot slots are rolled, as (min, max) (<see cref="CreatureRef.LootAccess.Slots"/>); null keeps the base template's.</summary>
    public (int Min, int Max)? LootSlots { get; init; }

    /// <summary>True switches random loot off, false switches it on (<see cref="CreatureRef.LootAccess.Disabled"/>: the random
    /// part only, the creature's own drop table still gives); null keeps the base template's.</summary>
    public bool? LootDisabled { get; init; }

    /// <summary>Enemy AI features to switch on for each creature (<see cref="CreatureRef.FeatureAccess.Enable(EnemyFeatures)"/>).
    /// <see cref="EnemyFeatures.None"/> (the default) changes nothing.</summary>
    public EnemyFeatures EnableFeatures { get; init; }

    /// <summary>Enemy AI features to switch off for each creature (<see cref="CreatureRef.FeatureAccess.Disable(EnemyFeatures)"/>).
    /// <see cref="EnemyFeatures.None"/> (the default) changes nothing.</summary>
    public EnemyFeatures DisableFeatures { get; init; }

    /// <summary>Private AI settings: reflection path (Enemy01BehaviorState by default, or "Component.path") to value
    /// text, e.g. ["aggroSetup.viewRange"] = "30", ["EnemyArsenalReference.arsenal"] = "&lt;guid&gt;".</summary>
    public Dictionary<string, string> Ai { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>For templates the game saves (villagers, tamed animals): remember the variant with the entity
    /// (Kiln.Saves EntityData of the registering mod) and apply it again after a restart. Enemies are DoNotSave.</summary>
    public bool Persist { get; init; }

    /// <summary>How far from its home each creature chases (metres, 0: no limit); null leaves what its spawner gave it. A creature
    /// block's <c>ai.leash</c>.</summary>
    internal double? Leash { get; init; }

    /// <summary>The display name when there is one, else the id.</summary>
    public override string ToString() => Name ?? Id;
}

/// <summary>Options for <see cref="Creatures.Spawn"/>.</summary>
public sealed class CreatureSpawnOptions
{
    /// <summary>A label stored with the tracked spawn record (<see cref="SpawnOptions.Tag"/>), so cleanup can select by it.</summary>
    public string? Tag { get; init; }

    /// <summary>Spawn behaviour switches, passed to the spawn (<see cref="SpawnOptions.Flags"/>).</summary>
    public SpawnFlags Flags { get; init; }

    /// <summary>Destroy the creature when the spawning mod unloads (default true; false leaves it, with the
    /// variant's changes reverted).</summary>
    public bool DespawnOnUnload { get; init; } = true;

    /// <summary>The model the creature is drawn with from the start (<see cref="CreatureRef.Model"/>, as a layer of the
    /// spawning mod); <see cref="GameModelRef.None"/>, the default, keeps its template's own. A model this game can't use
    /// is logged, and the creature still spawns. Since 0.2.0-dev.33.28.</summary>
    public GameModelRef Model { get; init; }
}

/// <summary>A natural-spawn rule: creatures of <see cref="Template"/> that random spawners create become
/// <see cref="Variant"/> with <see cref="Chance"/>.</summary>
/// <param name="Template">The template the spawners create: its name, display name or GUID text.</param>
/// <param name="Variant">The id of the registered variant that replaces it.</param>
/// <param name="Chance">The chance of the replacement, 0 to 1 (a rule outside that range is refused).</param>
/// <param name="NightOnly">The rule applies at night only.</param>
/// <param name="DayOnly">The rule applies by day only.</param>
public sealed record CreatureSpawnRule(string Template, string Variant, double Chance = 1, bool NightOnly = false,
    bool DayOnly = false);

/// <summary>The variant registry (per owner: a mod, or a data pack's "creatures" section).</summary>
[ServerOnly]
public static class CreatureVariants
{
    internal sealed class Entry
    {
        public object Registration = new();   // what its creatures are remembered by; kept when the owner registers it again
        public required CreatureVariant Variant;
        public required Creatures.OwnerKey Owner;
        public string Source = "";
        public Guid BaseId;
        public string BaseName = "";
    }

    internal sealed class Rule
    {
        public required CreatureSpawnRule Spec;
        public required Creatures.OwnerKey Owner;
        public string Source = "";
        public Guid TemplateId;
        public Guid BaseId;                 // the variant's base template
        public IDisposable? Replacement;    // kiln.gameplay swaps the spawn's template (base != template)
        public bool? ReplacementOn;         // day/night-gated replacement: the state applied now
    }

    private static readonly Dictionary<string, Entry> ById = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<Rule> Rules = [];
    // Absence can mean an unloaded area. Forget on destruction, replacement or a new world.
    // Keep the marker of the registration, without keeping its mod alive across a reload.
    private static readonly Dictionary<EntityId, (EntityRef Creature, string Id, object Registration)> Applied = [];
    private static readonly Dictionary<ModContext, Dictionary<EntityId, EntityRef>> Despawn = [];
    private static readonly Dictionary<EntityId, ModContext> SpawnedBy = [];
    private static long _session;
    private static EventSubscription? _destroyed;
    private static readonly HashSet<ModContext> Persisting = [];
    private static readonly Random Rng = new();
    private static EventSubscription? _natural;
    private const string PersistKey = "kiln.creatures.variant";

    /// <summary>Registered variants.</summary>
    public static IReadOnlyList<CreatureVariant> All => ById.Values.Select(e => e.Variant).ToList();

    /// <summary>Natural-spawn rules.</summary>
    public static IReadOnlyList<CreatureSpawnRule> SpawnRules => Rules.Select(r => r.Spec).ToList();

    /// <summary>The registered variant with this id (case-insensitive), or null.</summary>
    public static CreatureVariant? Get(string id) => ById.TryGetValue(id, out var e) ? e.Variant : null;

    internal static Entry? EntryOf(string id) => ById.TryGetValue(id, out var e) ? e : null;

    /// <summary>The variant applied to an entity in this session, or null.</summary>
    public static CreatureVariant? Of(EntityId entity)
    {
        if (_session != Lifecycle.ServerSession || !Applied.TryGetValue(entity, out var a) ||
            !ById.TryGetValue(a.Id, out var e) || e.Registration != a.Registration) return null;
        if (a.Creature.HasSerial) return Alive(a.Creature) ? e.Variant : null;
        try
        {
            var current = EntityRef.Of(entity);
            if (current.IsNone) return null;
            // Learn a delayed stamp for variant lookup only. It cannot prove who spawned this body.
            if (current.HasSerial) Applied[entity] = (current, a.Id, a.Registration);
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { }
        return e.Variant;
    }

    /// <summary>Registers a variant for the calling mod (removed when it unloads, or when the result is disposed).
    /// Tick thread or OnLoad.</summary>
    public static IDisposable Register(CreatureVariant variant)
    {
        // a late call of an unloaded mod registers nothing (the retired instance's own call: Add's 33.23 checks first)
        var key = Creatures.OwnerKey.Caller("CreatureVariants.Register", retiredChecks: true);
        if (!Creatures.TryOwner(key, "CreatureVariants.Register", out var owner, () => CheckAdd(variant, key.Mod?.Owner ?? 0)))
            return new Registration(static () => { });
        Add(variant, owner, "code");
        return new Registration(() => Remove(variant.Id, owner));
    }

    /// <summary>Applies a registered variant to an existing creature (layers of the variant's owner).</summary>
    public static IReadOnlyList<string> Apply(EntityId entity, string variantId)
    {
        if (!ById.TryGetValue(variantId, out var e)) throw new KeyNotFoundException($"no variant '{variantId}'");
        return ApplyTo(entity, e, natural: false);
    }

    /// <summary>Adds a natural-spawn rule for the calling mod (removed when it unloads, or when disposed).</summary>
    public static IDisposable AddSpawnRule(CreatureSpawnRule rule)
    {
        // a late call of an unloaded mod adds nothing (the retired instance's own call: AddRule's 33.23 checks first)
        if (!Creatures.TryOwner(Creatures.OwnerKey.Caller("CreatureVariants.AddSpawnRule", retiredChecks: true), "CreatureVariants.AddSpawnRule", out var owner,
                () => CheckRule(rule)))
            return new Registration(static () => { });
        var r = AddRule(rule, owner, "code");
        return new Registration(() =>
        {
            DropRule(r);
            Rules.Remove(r);
        });
    }

    // ---------------------------------------------------------------------------------------------- internals ----

    // what a source's variants are known by, for applying the source again
    internal static Dictionary<string, object> RegistrationsOf(Creatures.OwnerKey owner, string source) =>
        ById.Where(kv => kv.Value.Owner.Native == owner.Native && kv.Value.Source == source)
            .ToDictionary(kv => kv.Key, kv => kv.Value.Registration, StringComparer.OrdinalIgnoreCase);

    // Add's checks before it registers anything (also the retired instance's own Register, which then registers nothing): an
    // id and a base, an id no other owner holds, a base known now or later (not a typo).
    private static void CheckAdd(CreatureVariant v, ulong owner)
    {
        if (string.IsNullOrWhiteSpace(v.Id)) throw new ArgumentException("a variant needs an id");
        if (string.IsNullOrWhiteSpace(v.Base)) throw new ArgumentException($"variant {v.Id} needs a base template");
        if (ById.TryGetValue(v.Id, out var old) && old.Owner.Native != owner)
            throw new ArgumentException($"variant id '{v.Id}' belongs to {old.Owner.Name}");
        if (Resolve(v.Base) is null && !IsKnownLater(v.Base)) throw new ArgumentException($"variant {v.Id}: unknown base template '{v.Base}'");
    }

    // registration: what its creatures are remembered by (null: that of the owner's own variant with this id, else a new one)
    internal static Entry Add(CreatureVariant v, Creatures.OwnerKey owner, string source, object? registration = null)
    {
        CheckAdd(v, owner.Native);
        var e = new Entry { Variant = v, Owner = owner, Source = source };
        if ((registration ?? EntryOf(v.Id)?.Registration) is { } known) e.Registration = known;
        // a kiln.content clone that is not in kiln.spawn's list yet: keep it and resolve on first use
        if (!TryResolveBase(e))
            Backend.Current.Log(0, LogLevel.Info, $"Kiln.Creatures: variant {v.Id}: base '{v.Base}' is not loaded yet; resolved when it appears");
        ById[v.Id] = e;
        if (v.Persist && owner.Mod is { } mod) StartPersistPump(mod);
        return e;
    }

    // Base template: kiln.spawn's list (name, display name, GUID), else kiln.content's template data (clones are
    // registered there first). Sets BaseId/BaseName; false while it is not known yet.
    internal static bool TryResolveBase(Entry e)
    {
        if (e.BaseId != Guid.Empty) return true;
        if (Resolve(e.Variant.Base) is not { } t) return false;
        e.BaseId = t.Id;
        e.BaseName = t.Name;
        return true;
    }

    private static (Guid Id, string Name)? Resolve(string template)
    {
        if (Spawn.Lookup(template) is { } t) return (t.Id, t.Name);
        try
        {
            var g = Content.Templates.Get(template);
            if (g is not null && g.Guid != Guid.Empty) return (g.Guid, g.Name);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            // kiln.content's template data is unavailable: only kiln.spawn's list counts
        }
        return null;
    }

    // Names that may still appear: kiln.content clones register while packs apply, possibly after this section.
    private static bool IsKnownLater(string template)
    {
        try { return Content.Templates.Get(template) is not null; }
        catch { return false; }
    }

    internal static void Remove(string id, Creatures.OwnerKey owner)
    {
        if (ById.TryGetValue(id, out var e) && e.Owner.Native == owner.Native) ById.Remove(id);
    }

    // AddRule's checks before it adds anything (also the retired instance's own AddSpawnRule, which then adds nothing).
    private static void CheckRule(CreatureSpawnRule spec)
    {
        if (!ById.ContainsKey(spec.Variant)) throw new ArgumentException($"spawn rule: unknown variant '{spec.Variant}'");
        if (spec.Chance is < 0 or > 1) throw new ArgumentException("spawn rule: chance must be 0..1");
        if (Resolve(spec.Template) is null && !IsKnownLater(spec.Template))
            throw new ArgumentException($"spawn rule: unknown template '{spec.Template}'");
    }

    internal static Rule AddRule(CreatureSpawnRule spec, Creatures.OwnerKey owner, string source)
    {
        CheckRule(spec);
        var r = new Rule { Spec = spec, Owner = owner, Source = source };
        Rules.Add(r);
        EnsureNaturalHook();
        if (!Activate(r))
            Backend.Current.Log(0, LogLevel.Info, $"Kiln.Creatures: rule {spec.Template} -> {spec.Variant} waits for its templates to load");
        return r;
    }

    // A rule becomes active once both its template and its variant's base are known (clones can register later).
    private static bool Activate(Rule r)
    {
        if (r.TemplateId != Guid.Empty && r.BaseId != Guid.Empty) return true;
        if (Resolve(r.Spec.Template) is not { } t || !ById.TryGetValue(r.Spec.Variant, out var e) || !TryResolveBase(e)) return false;
        r.TemplateId = t.Id;
        r.BaseId = e.BaseId;
        if (r.BaseId != r.TemplateId && !r.Spec.NightOnly && !r.Spec.DayOnly) r.Replacement = Replace(r, r.Spec.Chance);
        if (r.BaseId != r.TemplateId && (r.Spec.NightOnly || r.Spec.DayOnly)) UpdateGatedRules();
        return true;
    }

    /// <summary>Polled (~every 0.4 s): rules and variants whose templates were not loaded yet.</summary>
    internal static void ResolvePending()
    {
        foreach (var r in Rules)
            if (r.TemplateId == Guid.Empty || r.BaseId == Guid.Empty)
                if (Activate(r)) Backend.Current.Log(0, LogLevel.Info, $"Kiln.Creatures: rule {r.Spec.Template} -> {r.Spec.Variant} is active now");
    }

    // A rule whose variant has another base template: kiln.gameplay swaps the spawner's template in its own spawn call.
    private static IDisposable? Replace(Rule r, double chance)
    {
        var outer = ModAttribution.Capture();
        outer.SwitchTo(r.Owner.Mod);  // the rule's mod owns the native rule (removed with it)
        try { return Gameplay.ReplaceNaturalSpawns(r.TemplateId, r.BaseId, chance); }
        catch (NotSupportedException e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Creatures: rule {r.Spec.Template} -> {r.Spec.Variant}: {e.Message}; skipped");
            return null;
        }
        finally { outer.Restore(); }
    }

    private static void DropRule(Rule r)
    {
        r.Replacement?.Dispose();
        r.Replacement = null;
    }

    // Day/night-gated replacement rules are switched in the native table when day turns to night (polled ~every 0.4 s).
    internal static void UpdateGatedRules()
    {
        if (Rules.Count == 0) return;
        bool? night = Time.Available && Time.Ready ? !Time.IsDay : null;
        foreach (var r in Rules)
        {
            if (r.TemplateId == Guid.Empty || r.BaseId == r.TemplateId || !(r.Spec.NightOnly || r.Spec.DayOnly)) continue;
            var on = night is { } n && (r.Spec.NightOnly ? n : !n);
            if (r.ReplacementOn == on) continue;
            r.ReplacementOn = on;
            DropRule(r);
            if (on) r.Replacement = Replace(r, r.Spec.Chance);
        }
    }

    /// <summary>Removes what an owner (and optionally one source) added. Returns variants + rules removed.</summary>
    internal static int RemoveOwned(Creatures.OwnerKey owner, string? source)
    {
        var ids = ById.Where(kv => kv.Value.Owner.Native == owner.Native && (source is null || kv.Value.Source == source))
            .Select(kv => kv.Key).ToList();
        foreach (var id in ids) ById.Remove(id);
        var gone = Rules.Where(r => r.Owner.Native == owner.Native && (source is null || r.Source == source)).ToList();
        foreach (var r in gone)
        {
            DropRule(r);
            Rules.Remove(r);
        }
        return ids.Count + gone.Count;
    }

    internal static void Retire(ModContext mod)
    {
        var key = new Creatures.OwnerKey(mod.Owner, mod, mod.Info.Id);
        RemoveOwned(key, null);
        Persisting.Remove(mod);
        CheckWorld();
        if (Despawn.Remove(mod, out var list))
            foreach (var (id, body) in list)
            {
                if (!SpawnedBy.TryGetValue(id, out var owner) || owner != mod) continue;
                SpawnedBy.Remove(id);
                DestroyOwn(body);
            }
    }

    private static void DestroyOwn(EntityRef body)
    {
        // IsAlive alone permits an id-only match when an incarnation is temporarily unavailable.
        try { if (body.HasSerial && EntityRef.Of(body.Id) == body) Spawn.Destroy(body.Id); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or SpawnException or ArgumentException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Creatures: could not remove {body.Id} on unload. {e.Message}");
        }
    }

    private static void CheckWorld()
    {
        if (_session == Lifecycle.ServerSession) return;
        _session = Lifecycle.ServerSession;
        Applied.Clear();
        SpawnedBy.Clear();
        Despawn.Clear();
    }

    private static void TrackWorld()
    {
        CheckWorld();
        if (_destroyed != null) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            _destroyed = Events.OnBeforeMods<EntityDestroyedEvent>(static e =>
            {
                Applied.Remove(e.Entity);
                ForgetDespawn(e.Entity);
            });
        }
        finally { ModContext.CurrentMod = outer; }
    }

    // A DespawnOnUnload spawn has landed (tick thread, as the unload). A mod that only spawns calls nothing else that
    // subscribes the unload cleanup, so subscribe it here; a mod that unloaded while the spawn was under way is past its
    // cleanup, so its creature goes at once (false: destroyed).
    internal static bool TrackDespawn(ModContext mod, EntityId e)
    {
        TrackWorld();
        var body = RefOf(e);
        if (mod.Gone || !Creatures.Watch(mod))
        {
            DestroyOwn(body);
            return false;
        }
        ForgetDespawn(e);
        if (!Despawn.TryGetValue(mod, out var l)) Despawn[mod] = l = [];
        l[e] = body;
        SpawnedBy[e] = mod;
        return true;
    }

    // the id with its serial; a ref without one (no entity source gives serials) checks only that the id exists, as before
    private static EntityRef RefOf(EntityId e)
    {
        try { return EntityRef.Of(e) is { IsNone: false } r ? r : new EntityRef(e, 0); }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { return new EntityRef(e, 0); }
    }

    private static bool Alive(EntityRef r)
    {
        try { return r.IsAlive; }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { return true; }
    }

    // the creature is somebody else's now (a pet's body, Kiln.Pets): the unload of the mod that spawned it leaves it
    internal static void ForgetDespawn(EntityId e)
    {
        if (SpawnedBy.Remove(e, out var mod) && Despawn.TryGetValue(mod, out var list)) list.Remove(e);
    }

    // noLeash: why its spawn could not make room for a leash
    internal static IReadOnlyList<string> ApplyTo(EntityId entity, Entry e, bool natural, string? noLeash = null)
    {
        // A variant of a mod that is gone (its spawn landed after the unload began: a mod's unload inside the spawn's
        // handlers) applies nothing: no layer, no record, no saved mark, no event. Its layers would be refused one by one
        // anyway (a gone owner's key), but its record and its EntityData mark would stay with nobody to take them back.
        if (ModContext.Skips("CreatureVariants.Apply", e.Owner.Mod)) return [];
        var v = e.Variant;
        var c = new CreatureRef(entity, e.Owner);
        var errors = new List<string>();
        void Try(string what, Action a)
        {
            try { a(); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or KeyNotFoundException)
            {
                errors.Add($"{what}: {ex.Message}");
            }
        }
        if (v.Level is { } lv) Try("level", () => c.Level = lv);
        if (v.Faction is { } f) Try("faction", () => c.Faction = f);
        if (v.Scale is { } s) Try("scale", () => c.Scale = s);
        if (v.XpFactor is { } x) Try("xp", () => c.XpFactor = x);
        if (v.SpeedFactor is { } sp) Try("speed", () => c.SpeedFactor = sp);
        if (v.DamageFactor is { } d) Try("damage", () => c.DamageFactor = d);
        foreach (var (k, val) in v.Resistances) Try($"resistance {k}", () => c.Resistance[k] = val);
        if (v.LootLabels is { } ll) Try("loot labels", () => c.Loot.Labels = ll);
        if (v.LootSlots is { } ls) Try("loot slots", () => c.Loot.Slots = ls);
        if (v.LootDisabled is { } ld) Try("loot disabled", () => c.Loot.Disabled = ld);
        if (v.EnableFeatures != 0) Try("features on", () => c.Features.Enable(v.EnableFeatures));
        if (v.DisableFeatures != 0) Try("features off", () => c.Features.Disable(v.DisableFeatures));
        foreach (var (path, val) in v.Ai) Try($"ai {path}", () => c.Ai.Set(path, val));
        if (v.Leash is { } m) Try("leash", () =>
        {
            if (noLeash != null) throw new NotSupportedException(noLeash);
            c.SetLeash(m);
        });
        TrackWorld();
        Applied[entity] = (RefOf(entity), v.Id, e.Registration);
        CreatureModelLayers.SetVariant(entity, v.Id);
        if (v.Persist && e.Owner.Mod is { } mod) Persist(mod, entity, v.Id);
        if (errors.Count > 0)
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Creatures: variant {v.Id} on {entity}: " + string.Join("; ", errors));
        if (Events.HasSubscribers<CreatureVariantAppliedEvent>()) Events.Post(new CreatureVariantAppliedEvent(entity, v, natural));
        return errors;
    }

    // Creatures.Spawn refuses this name itself, before kiln.spawn is asked for a creature: null (thrown here), a variant whose
    // base is not loaded, a blank name or an empty GUID, or no kiln.spawn. What only kiln.spawn can tell (an unknown template)
    // is not one: it would have to be asked. For the retired instance's own call: true sends it to that refusal, and nothing
    // can spawn on the way; it changes nothing (TryResolveBase would keep the base it finds).
    internal static bool RefusedBeforeSpawning(string variantOrTemplate)
    {
        if (EntryOf(variantOrTemplate) is { } e)
        {
            if (e.BaseId == Guid.Empty && Resolve(e.Variant.Base) is null) return true;
        }
        else if (string.IsNullOrWhiteSpace(variantOrTemplate) || (Guid.TryParse(variantOrTemplate, out var g) && g == Guid.Empty)) return true;
        return !global::Kiln.Spawn.Available;
    }

    // mod: the spawning mod (Creatures.Spawn's caller; null: Kiln's own spawn)
    internal static async Task<EntityId> SpawnVariant(Entry e, WorldPosition pos, float yaw, CreatureSpawnOptions o, ModContext? mod)
    {
        if (!TryResolveBase(e)) throw new SpawnException($"variant {e.Variant.Id}: base template '{e.Variant.Base}' is not loaded", 2);
        // by name: kiln.spawn finds kiln.content clones by name as soon as they are registered
        string? noLeash = null;
        var settings = e.Variant.Leash != null ? ChaseLeash.For(e.BaseName, out noLeash) : null;
        // Spawn.Entity completes before it returns (Task.FromResult), so this runs in the same call and is never a
        // dropped continuation; Creatures.Spawn promises as much. If that ever changes, tracking must move before the await.
        var id = await Spawn.Entity(e.BaseName, pos, yaw, new SpawnOptions { Tag = o.Tag, Flags = o.Flags, Components = settings != null ? [settings] : null });
        if (o.DespawnOnUnload && mod != null && !TrackDespawn(mod, id)) return id;  // the mod is gone: no layers for it
        ApplyTo(id, e, natural: false, noLeash);
        CreatureModelLayers.ApplySpawn(mod, id, o.Model);
        return id;
    }

    internal static async Task<EntityId> SpawnPlain(string template, WorldPosition position, float yaw, CreatureSpawnOptions o, ModContext? mod)
    {
        var id = await Spawn.Entity(template, position, yaw, new SpawnOptions { Tag = o.Tag, Flags = o.Flags });  // completes at once (SpawnVariant)
        if (o.DespawnOnUnload && mod != null && !TrackDespawn(mod, id)) return id;
        CreatureModelLayers.ApplySpawn(mod, id, o.Model);
        return id;
    }

    // ---- natural spawns ----

    private static void EnsureNaturalHook()
    {
        if (_natural != null) return;
        // one global handler (no mod context: it lives as long as Kiln.Creatures)
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try { _natural = Events.On<NaturalSpawnEvent>(OnNaturalSpawn, EventPriority.Low); }
        finally { ModContext.CurrentMod = outer; }
    }

    private static void OnNaturalSpawn(NaturalSpawnEvent ev)
    {
        if (ev.Canceled || Rules.Count == 0) return;
        if (ev.Replaced)
        {
            // kiln.gameplay already rolled the chance and swapped the template to a variant's base
            foreach (var r in Rules)
            {
                if (r.Replacement is null || r.BaseId != ev.Template || !ById.TryGetValue(r.Spec.Variant, out var ve)) continue;
                ApplyTo(ev.Entity, ve, natural: true);
                return;
            }
            return;
        }
        bool? night = null;
        foreach (var r in Rules)
        {
            if (r.TemplateId != ev.Template || r.BaseId != r.TemplateId) continue;
            if (r.Spec.NightOnly || r.Spec.DayOnly)
            {
                night ??= Time.Available && Time.Ready ? !Time.IsDay : null;
                if (night is null || (r.Spec.NightOnly && night == false) || (r.Spec.DayOnly && night == true)) continue;
            }
            if (r.Spec.Chance < 1 && Rng.NextDouble() >= r.Spec.Chance) continue;
            if (!ById.TryGetValue(r.Spec.Variant, out var e)) continue;
            ApplyTo(ev.Entity, e, natural: true);
            return;
        }
    }

    // ---- persistence (saved templates only) ----

    private sealed class VariantMark
    {
        public string Id { get; set; } = "";
    }

    private static void Persist(ModContext mod, EntityId e, string id)
    {
        var outer = ModAttribution.Capture();
        outer.SwitchTo(mod);
        try
        {
            if (EntityData.Available && EntityData.IsPersistent(e)) EntityData.Set(e, PersistKey, new VariantMark { Id = id });
        }
        catch (Exception ex)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Creatures: cannot persist variant {id} on {e}: {ex.Message}");
        }
        finally { outer.Restore(); }
    }

    // Every ~2 s, in the mod's own context: entities whose saved EntityData names one of its variants get it again
    // (after a restart the entity is re-matched by kiln.saves; ids change).
    private static void StartPersistPump(ModContext mod)
    {
        if (!Persisting.Add(mod)) return;
        ulong n = 0;
        mod.Tick.Pre += (in TickInfo _) =>
        {
            if (++n % 50 != 0 || !Persisting.Contains(mod) || !EntityData.Available) return;
            foreach (var e in EntityData.Entities)
            {
                if (Of(e) != null || !EntityData.TryGet<VariantMark>(e, PersistKey, out var m)) continue;
                if (ById.TryGetValue(m.Id, out var entry) && entry.Owner.Mod == mod) ApplyTo(e, entry, natural: false);
            }
        };
    }

    private sealed class Registration(Action dispose) : IDisposable
    {
        private Action? _d = dispose;
        public void Dispose() => Interlocked.Exchange(ref _d, null)?.Invoke();
    }
}

public static partial class Creatures
{
    /// <summary>Spawns a variant (by id) or a plain template (by name/GUID) and applies the variant's overrides in
    /// the same step, before any client sees the creature. The task is complete when it returns. Tick thread.</summary>
    /// <remarks>A late call (code of a mod that already unloaded: its thread, a timer, or an await that resumes after the
    /// unload) spawns nothing: the task is complete with <see cref="EntityId.None"/>, and kiln.log says so once. Since 1.0;
    /// before, the creature was spawned (and with <see cref="CreatureSpawnOptions.DespawnOnUnload"/> false it stayed).</remarks>
    [TickThreadOnly]
    public static Task<EntityId> Spawn(string variantOrTemplate, WorldPosition position, float yawDegrees = 0,
        CreatureSpawnOptions? options = null)
    {
        // before the tick check: a late call from a thread or a timer answers too, and never throws there. The retired
        // instance's own call gets 33.23's tick check (on a worker, its refusal), then spawns nothing (33.23 spawned there).
        if (!ModContext.TryCallerOrRetired("Creatures.Spawn", out var mod)) return Task.FromResult(EntityId.None);
        Services.RequireTickThread("Creatures.Spawn");
        // (a name 33.23 refused before it asked kiln.spawn goes on to that refusal: a throw, or a faulted task)
        if (!(mod is { Alive: false } && CreatureVariants.RefusedBeforeSpawning(variantOrTemplate)) && ModContext.LateCall("Creatures.Spawn", mod))
            return Task.FromResult(EntityId.None);
        var o = options ?? new CreatureSpawnOptions();
        if (CreatureVariants.EntryOf(variantOrTemplate) is { } e) return CreatureVariants.SpawnVariant(e, position, yawDegrees, o, mod);
        return CreatureVariants.SpawnPlain(variantOrTemplate, position, yawDegrees, o, mod);
    }
}
