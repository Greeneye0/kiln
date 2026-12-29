// SPDX-License-Identifier: MIT
// Managed API over kiln.creatures (native/core/abi/services/kiln_creatures.h). Usage: docs/kiln/services/creatures.md.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>
/// What one creature or NPC is and does at runtime, server-authoritative: the creature catalog, per-creature values
/// (level, faction, scale, resistances, speed, damage, XP, loot, AI feature switches, home) and private AI settings,
/// variants (a base template plus overrides) spawned or applied to natural spawns, AI state/target events and commands.
/// </summary>
/// <remarks>
/// <para>Changes a mod makes are layers of that mod: when it unloads (or calls <see cref="CreatureRef.Reset"/>) the
/// creature goes back to the value it had before (or to another mod's layer). A creature that despawns takes its
/// layers with it. Everything that touches the world runs on the tick thread (handlers, <c>OnLoad</c>, continuations
/// after <c>await</c>); other threads get <see cref="InvalidOperationException"/>. The catalog reads from any thread.</para>
/// <para>Vanilla clients see the results through the game's own replication (health, level, faction, transforms, AI
/// state, attacks). The server marks the components Kiln writes as changed so they replicate like game writes.</para>
/// </remarks>
[ServerOnly]
public static unsafe partial class Creatures
{
    static Creatures() => EnsureListener();

    /// <summary>True when kiln.creatures is loaded on this build (capability <c>kiln.creatures</c>).</summary>
    [AnyThread]
    public static bool Available => CreaturesNative.T != null;

    /// <summary>What works on this build (null when unavailable). Any thread.</summary>
    [AnyThread]
    public static CreaturesStatus? Status
    {
        get
        {
            var t = CreaturesNative.T;
            if (t == null) return null;
            var s = new CreaturesNative.Status { Size = (uint)sizeof(CreaturesNative.Status) };
            if (t->GetStatus(&s) != CreaturesNative.Ok) return null;
            return new CreaturesStatus(s.Slots != 0, s.Ai != 0, s.Ready != 0, s.Arsenals != 0, s.Reflection != 0,
                s.Commands != 0, s.Marks != 0, s.LabReady != 0, (int)s.Catalog, (int)s.CatalogLoaded,
                (int)s.EngineCreatures, (int)s.ArsenalCount, (int)s.Entities, (int)s.Layers, (int)s.PrivateCopies,
                (int)s.PendingFree, s.StateChanges, s.EventsDelivered, s.EventsDropped, s.CommandsSent, s.MarksWritten,
                s.CopyReads);
        }
    }

    /// <summary>creatures.stats (since 0.2.0-dev.32.17; Kiln's own, for Kiln.Admin's creature_stats): the two numbers of the
    /// game's creature formulas that are in its code, not its data (MaxHealth's growth per level, an attack's attribute
    /// points per level), which kiln.creatures reads from the running exe at the addresses sigdb captured on this build.
    /// Null when kiln.creatures is not here or did not read them on this build (the creatures.stats row says why): there
    /// is no number of Kiln's to use instead. Any thread.</summary>
    [AnyThread]
    internal static (float HealthGrowthPerLevel, float AttributePointsPerLevel)? FormulaValues
    {
        get
        {
            var t = CreaturesNative.T;
            if (t == null) return null;
            var s = new CreaturesNative.Status { Size = (uint)sizeof(CreaturesNative.Status) };
            if (t->GetStatus(&s) != CreaturesNative.Ok) return null;
            return s.HealthGrowthPerLevel > 0 && s.AttributePointsPerLevel > 0 ? (s.HealthGrowthPerLevel, s.AttributePointsPerLevel) : null;
        }
    }

    // ------------------------------------------------------------------------------------------------ catalog ----

    private static IReadOnlyList<CreatureTemplate>? _templates;
    private static Dictionary<Guid, CreatureTemplate>? _byId;
    private static ulong _rowsRevision;  // RegistryRows.Revision the list was read with (0: no rows)

    /// <summary>Every creature/NPC template Kiln knows (enemy AI, wildlife, animals, villagers), sorted by name. Any
    /// thread. <see cref="CreatureTemplate.IsLoaded"/> is filled in once the world runs. The values the creatures registry
    /// covers (level, levelMax, faction, scale, xp, loot slots) are the registry's result wherever a writer changed them
    /// (registry edits, data packs; since 0.2.0-dev.32, the Gate's one reader), read again at each registry generation.</summary>
    public static IReadOnlyList<CreatureTemplate> Templates
    {
        get
        {
            var list = _templates;
            var s = Status;
            var rows = RegistryReads.Rows;
            var revision = rows?.Revision ?? 0;
            // reload once the LOADED bits are known (the engine check runs at the first steps), and at each new read of the
            // registry's rows (a generation, or registry.json rebuilt within one)
            if (list != null && revision == _rowsRevision &&
                (s is null || (list.Count == s.Catalog && list.Count(t => t.IsLoaded && !t.IsRuntime) == s.CatalogLoaded))) return list;
            var t = CreaturesNative.T;
            if (t == null) return [];
            var n = t->TemplateCount();
            var res = new List<CreatureTemplate>((int)n);
            for (uint i = 0; i < n; i++)
            {
                var nt = new CreaturesNative.Template { Size = (uint)sizeof(CreaturesNative.Template) };
                if (t->TemplateAt(i, &nt) == CreaturesNative.Ok) res.Add(Convert(in nt));
            }
            if (rows is not null && rows.Any("creatures")) res = WithRegistry(res, rows);
            _byId = res.ToDictionary(x => x.Id);
            _rowsRevision = revision;
            return _templates = res;
        }
    }

    // ---- the creatures registry's values (the Gate's one reader)

    /// <summary>The creatures registry's id of each template (its rule, schema/registry/creatures.json "ids"): the name in
    /// lower case, game:template_&lt;first 8 hex digits of the GUID&gt; without one; of templates sharing a name, one whose
    /// GUID-suffixed id the rows name takes that id, and the plain name is given only when one template is left for it.</summary>
    internal static Dictionary<Guid, string> RegistryIds(IReadOnlyList<CreatureTemplate> list, RegistryRows rows)
    {
        var ids = new Dictionary<Guid, string>(list.Count);
        foreach (var group in list.GroupBy(x => x.Name.Length > 0 ? "game:" + x.Name.ToLowerInvariant() : $"game:template_{x.Id.ToString("N")[..8]}", StringComparer.Ordinal))
        {
            var same = group.ToList();
            if (same.Count == 1)
            {
                ids[same[0].Id] = group.Key;
                continue;
            }
            var plain = new List<CreatureTemplate>();
            foreach (var x in same)
            {
                var suffixed = $"{group.Key}~{x.Id.ToString("N")[..8]}";
                if (rows.Entry("creatures", suffixed) is not null) ids[x.Id] = suffixed;
                else plain.Add(x);
            }
            if (plain.Count == 1) ids[plain[0].Id] = group.Key;
            else if (rows.Entry("creatures", group.Key) is not null)
                RegistryReads.LogOnce(LogLevel.Warn, $"creatures: {plain.Count} templates are named {group.Key[5..]}: Creatures.Templates shows the game's values of them, not the registry's ({group.Key})");
        }
        return ids;
    }

    /// <summary>A template with the registry's result of each field a writer changed.</summary>
    internal static CreatureTemplate WithRegistry(CreatureTemplate t, IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonNode?> f)
    {
        var r = t;
        if (f.TryGetValue("level", out var level) && RegistryReads.Number(level) is { } lv) r = r with { Level = (int)lv };
        if (f.TryGetValue("levelMax", out var levelMax) && RegistryReads.Number(levelMax) is { } lm) r = r with { LevelMax = (int)lm };
        if (f.TryGetValue("faction", out var faction) && faction is System.Text.Json.Nodes.JsonValue fv && fv.TryGetValue(out string? fn) &&
            Enum.TryParse<Faction>(fn, true, out var parsed) && Enum.IsDefined(parsed))
            r = r with { Faction = parsed };
        if (f.TryGetValue("scale", out var scale) && RegistryReads.Number(scale) is { } sc) r = r with { Scale = (float)sc };
        if (f.TryGetValue("xp", out var xp) && RegistryReads.Number(xp) is { } x) r = r with { XpMod = (float)x };
        if (f.TryGetValue("loot.slots.min", out var smin) && RegistryReads.Number(smin) is { } lo) r = r with { LootSlotsMin = (int)lo };
        if (f.TryGetValue("loot.slots.max", out var smax) && RegistryReads.Number(smax) is { } hi) r = r with { LootSlotsMax = (int)hi };
        return r;
    }

    private static List<CreatureTemplate> WithRegistry(List<CreatureTemplate> list, RegistryRows rows)
    {
        var ids = RegistryIds(list, rows);
        for (var i = 0; i < list.Count; i++)
            if (ids.TryGetValue(list[i].Id, out var id) && rows.Entry("creatures", id) is { } fields)
                list[i] = WithRegistry(list[i], fields);
        return list;
    }

    /// <summary>A catalog template by name ("Enemy_Vukah_Melee"), display name ("Vukah") or GUID text; null if none.</summary>
    public static CreatureTemplate? Template(string nameOrGuid)
    {
        if (Guid.TryParse(nameOrGuid, out var g)) return Template(g);
        var t = CreaturesNative.T;
        if (t == null || string.IsNullOrEmpty(nameOrGuid)) return null;
        var s = new CreaturesNative.Utf8(nameOrGuid);
        var nt = new CreaturesNative.Template { Size = (uint)sizeof(CreaturesNative.Template) };
        fixed (byte* p = s.Bytes)
            if (t->TemplateFind(s.Str(p), &nt) != CreaturesNative.Ok) return null;
        return Template(nt.Guid.ToGuid()) ?? Convert(in nt);
    }

    /// <summary>What a creature of a template is called (CreatureInfo): the template's display name, else derived from the name,
    /// else from the entity's id. Never throws.</summary>
    internal static (string Name, DisplayNameSource Source) NameOf(Guid template, string? templateName, EntityId entity)
    {
        try
        {
            // the catalog read once is enough to name one: Template() re-checks the catalog's loaded state at each call
            var known = template == Guid.Empty ? null : _byId is { } byId && byId.TryGetValue(template, out var c) ? c : Template(template);
            if (known is { } t) return (t.DisplayName, t.DisplayNameSource);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            // named from the name below
        }
        return (DisplayNames.Derived(templateName, entity.IsNone ? null : $"entity_{entity.Value:x8}"), DisplayNameSource.Derived);
    }

    /// <summary>A catalog template by GUID from the catalog already read (read once when none is), without checking whether the
    /// catalog has changed since: the cheap lookup of a hit's rank (CreatureRanks.RankOfEntity, any thread).</summary>
    internal static CreatureTemplate? Known(Guid id) =>
        _byId is { } byId ? byId.TryGetValue(id, out var t) ? t : null : Template(id);

    /// <summary>A catalog template by GUID; null if it is not a creature/NPC template.</summary>
    public static CreatureTemplate? Template(Guid id)
    {
        _ = Templates;
        return _byId != null && _byId.TryGetValue(id, out var t) ? t : null;
    }

    private static CreatureTemplate Convert(in CreaturesNative.Template t)
    {
        fixed (byte* n = t.Name)
        fixed (byte* d = t.Display)
            return new CreatureTemplate(t.Guid.ToGuid(), CreaturesNative.Text(n, 128), CreaturesNative.Text(d, 64),
                (CreatureKind)t.Kind, (CreatureFlags)t.Flags, FactionNames.FromCatalog(t.Faction), (int)t.Level, (int)t.LevelMax,
                t.EnemyClass == byte.MaxValue ? -1 : t.EnemyClass, t.Arsenal.ToGuid(), t.LootLabels.ToGuid(), t.LootSlotsMin,
                t.LootSlotsMax, t.XpMod, t.Scale, t.Model.ToGuid(), t.AnimationGraph.ToGuid());
    }

    // ------------------------------------------------------------------------------------------------ entities ----

    /// <summary>A handle on one creature (any entity id; check <see cref="CreatureRef.Exists"/>).</summary>
    public static CreatureRef Of(EntityId entity) => new(entity, OwnerKey.Caller("Creatures.Of", LateCallKind.StillReads));

    /// <summary>What carries a body right now: the ground, nothing, or water. For a creature, an NPC or a player, on the
    /// server and on a player's own game (there by the id this game knows the body by, from the flags the server sends, so
    /// about one step behind). One read; nothing is installed and nothing runs until you ask. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    /// <remarks><see cref="BodyFooting.Unknown"/> rather than a guess: no such body here, a call that isn't on the world's
    /// thread, a body the game isn't simulating yet, a dead one, a climbing or hanging one, one that rides something, a
    /// villager who stands (the game raises no flag for that on one), or a Kiln whose player-state service is off. A body in
    /// a pose an animation gives it (a jump clip of an ability) reads by what the game's own flags say. A creature the server
    /// isn't moving (nobody near) keeps the flags of its last step, and one Kiln walks along the ground in flight
    /// (<c>FlightVelocity.StayOnGround</c>) flies to the game.</remarks>
    [TickThreadOnly]
    public static BodyFooting FootingOf(EntityId body) => PlayerStates.FootingOf(body);

    /// <summary>Creatures (enemy AI, villagers and animals of the catalog) within <paramref name="radius"/> metres of
    /// <paramref name="center"/>, nearest first. Tick thread.</summary>
    [TickThreadOnly]
    public static IReadOnlyList<EntityId> Near(WorldPosition center, double radius, CreatureKind? kind = null)
    {
        Services.RequireTickThread("Creatures.Near");
        var found = new List<(EntityId e, double d)>();
        foreach (var e in World.Find("Faction"))
        {
            if (e.IsPlayer || !World.TryGetPosition(e, out var p)) continue;
            var d = p.DistanceTo(center);
            if (d > radius) continue;
            var info = Kiln.Spawn.Inspect(e);
            if (info?.Template is not { } g || Template(g) is not { } t || t.Flags.HasFlag(CreatureFlags.Weakspot)) continue;
            if (kind is { } k && t.Kind != k) continue;
            found.Add((e, d));
        }
        return found.OrderBy(x => x.d).Select(x => x.e).ToList();
    }

    /// <summary>The JSON field list of a template component ("Enemy01BehaviorState", "Aggro", "EnemyScaling", ...)
    /// from the game's reflection: what <see cref="CreatureRef.Ai"/> accepts. Any thread.</summary>
    [RequiresCapability("kiln.creatures")]
    public static string AiFields(string component = "Enemy01BehaviorState")
    {
        var t = CreaturesNative.Require("Creatures.AiFields");
        var s = new CreaturesNative.Utf8(component);
        fixed (byte* p = s.Bytes)
        {
            var name = s.Str(p);
            var text = NativeText.Read((b, cap, len) => t->AiFields(name, b, cap, len), out var rc);
            if (rc != CreaturesNative.Ok) throw new ArgumentException($"{component}: {CreaturesNative.Describe(rc)}");
            return text;
        }
    }

    /// <summary>Rebuilds private AI copies from the shared template data (all entities, or one) and re-applies the
    /// overrides; Kiln.Creatures does this itself after a content (template data) change. Tick thread.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public static int RefreshCopies(EntityId entity = default)
    {
        var t = Tick("Creatures.RefreshCopies");
        uint n = 0;
        t->AiRefresh(entity.Value, &n);
        return (int)n;
    }

    // ------------------------------------------------------------------------------------------------ owners ----

    /// <summary>Who a layer belongs to: a mod (its native owner) or a named owner such as a data pack.</summary>
    internal readonly record struct OwnerKey(ulong Native, ModContext? Mod, string Name, bool Late = false)
    {
        /// <summary>The calling mod's key (its unload cleanup is subscribed), or the key of no one (<see cref="IsNone"/>)
        /// for Kiln's own call outside a mod. A late call (code of a mod that already unloaded: its dead instance, or its
        /// own thread, timer or await with no mod on it) gets a key marked <see cref="Late"/>: every change made through it
        /// does nothing (<see cref="TryOwner"/>), and nothing is subscribed on the retired mod.</summary>
        /// <param name="api">The member, for the log line.</param>
        /// <param name="kind">How the log line reads (<see cref="ModContext.LateCall"/>).</param>
        /// <param name="retiredChecks">The member goes on to <see cref="TryOwner"/> with its 33.23 checks. The retired
        /// instance's own call then passes here without a log line: those checks run first and <see cref="TryOwner"/> logs
        /// after them, so a call one of them throws for leaves no "did nothing" line.</param>
        public static OwnerKey Caller(string api, LateCallKind kind = LateCallKind.DidNothing, bool retiredChecks = false)
        {
            ModContext? mod;
            var passed = retiredChecks ? ModContext.TryCallerOrRetired(api, out mod, kind) : ModContext.TryCaller(api, out mod, kind);
            if (!passed) return new OwnerKey(0, mod, mod?.Info.Id ?? "", Late: true);
            if (mod is null) return default;
            // the retired instance (retiredChecks), or the mod went meanwhile
            if (!mod.Alive || !Watch(mod)) return new OwnerKey(0, mod, mod.Info.Id, Late: true);
            return new OwnerKey(mod.Owner, mod, mod.Info.Id);
        }

        public bool IsNone => Native == 0;

        /// <summary>A synthetic owner for a name (packs: "pack:&lt;mod&gt;"); high bit set so it never meets a core owner id.</summary>
        public static OwnerKey Named(string name)
        {
            ulong h = 14695981039346656037ul;
            foreach (var b in System.Text.Encoding.UTF8.GetBytes(name)) h = (h ^ b) * 1099511628211ul;
            return new OwnerKey(h | (1ul << 63), null, name);
        }
    }

    internal static OwnerKey RequireOwner(OwnerKey o, string api) =>
        o.IsNone ? throw new InvalidOperationException($"{api}: call it from mod code (changes belong to a mod)") : o;

    /// <summary>A change through <paramref name="o"/> must do nothing: the key is a late call's (<see cref="OwnerKey.Caller"/>),
    /// or the mod it belongs to is gone (a handle the mod kept, used by its code after the unload). Logged once per mod and
    /// <paramref name="api"/>. Kiln's own keys (a named owner, or none) never are. Only public members ask: Kiln's own
    /// cleanups use the internal writes, which take any key.</summary>
    /// <param name="o">The key the member acts through.</param>
    /// <param name="api">The member, for the log line.</param>
    /// <param name="retired">The member's 33.23 checks that came before it acted (its tick check, its argument checks), run
    /// for the retired instance's own call only (Kiln running the mod's code as it unloads: the instance, no longer alive, on
    /// the thread; <see cref="ModContext.TryCallerOrRetired(string, out ModContext?, LateCallKind)"/>): they throw for it as in
    /// 33.23 (on a worker, the tick refusal), and then it does nothing. 33.23 acted there (a Retiring handler runs before the
    /// mod's native owner is revoked, so kiln.creatures took the call), and 1.0 makes no retired mod act again (1.0, DECISIONS
    /// "the retired instance keeps its 33.23 throw everywhere"). Null: a member that threw nothing before it acted.</param>
    internal static bool IsLate(OwnerKey o, string api, Action? retired = null)
    {
        if (o.Mod is { } mod)
        {
            if (!mod.Gone && !o.Late) return false;
            if (retired is not null && ModContext.TryCallerOrRetired(api, out var current) && current is { Alive: false } && ReferenceEquals(current, mod))
                retired();
            ModContext.LateCall(api, mod);
            return true;
        }
        if (!o.Late) return false;
        ModContext.LateCall(api, null);  // the log line, when this thread is the late code's
        return true;
    }

    /// <summary><see cref="RequireOwner"/> for a public member that changes something: false for a late call
    /// (<see cref="IsLate"/>, the retired instance's own call after <paramref name="retired"/>), and the member does nothing;
    /// else the owner (Kiln's own call outside a mod still throws, as before).</summary>
    internal static bool TryOwner(OwnerKey o, string api, out OwnerKey owner, Action? retired = null)
    {
        owner = o;
        if (IsLate(o, api, retired)) return false;
        RequireOwner(o, api);
        return true;
    }

    private static readonly HashSet<ModContext> WatchedMods = [];

    // Subscribes Kiln.Creatures' unload cleanup (Retire) once per loaded mod instance (a reload's new context gets its
    // own): OwnerKey.Caller and a DespawnOnUnload spawn. False when the mod is gone: then nothing is subscribed (it would
    // never run) and the caller backs out. Checked and subscribed under one lock, so a second caller that finds the mod
    // watched knows its cleanup is in place.
    internal static bool Watch(ModContext mod)
    {
        lock (WatchedMods)
        {
            if (WatchedMods.Contains(mod)) return true;
            if (!mod.TryOnRetiring(() => Retire(mod))) return false;
            WatchedMods.Add(mod);
            return true;
        }
    }

    // The mod unloads: its layers and private copies, variants, spawn rules and DespawnOnUnload spawns go.
    private static void Retire(ModContext mod)
    {
        lock (WatchedMods) WatchedMods.Remove(mod);
        CreatureVariants.Retire(mod);
        try { MovingGame.Moves.Drop(mod); } catch (Exception) { }  // before the guard orders: a move gives its creature back to one
        try { Guarding.Retire(mod); } catch (Exception) { }
        try { Arsenals.Retire(mod); } catch (Exception) { }
        ForgetHolds(mod.Owner);
        DeathLoot.Retire(mod.Owner);
        try { CreatureModelLayers.Retire(mod.Owner); } catch (Exception) { }
        var t = CreaturesNative.T;
        if (t != null) t->ReleaseOwner(mod.Owner);
    }

    internal static CreaturesNative.Table* Tick(string api)
    {
        var t = CreaturesNative.Require(api);
        Services.RequireTickThread(api);
        return t;
    }

    // Tick's checks alone (kiln.creatures loaded, the tick thread), for code outside an unsafe context: the checks the
    // unloading instance's own call reaches before it does nothing.
    internal static void RequireTick(string api) => Tick(api);

    // One key per value of one creature changed by one mod: a handler that writes again waits for the next step.
    internal static readonly ChangeNotices<CreatureChangedEvent, (EntityId, string, string)> Notices = new("kiln.creatures");

    /// <summary>Posts <see cref="CreatureChangedEvent"/> for a change the calling mod made on one creature. Built only
    /// while someone subscribes; a write made while one is being dispatched posts at the next step
    /// (<see cref="ChangeNotices{TEvent,TKey}"/>).</summary>
    internal static void Changed(EntityId entity, string what)
    {
        if (!Events.HasSubscribers<CreatureChangedEvent>()) return;
        var origin = ModContext.CurrentMod?.Info.Id ?? "";
        Notices.Post((entity, what, origin), new CreatureChangedEvent(entity, what, origin), entity);
    }

    // ------------------------------------------------------------------------------------------------- holds ----

    /// <summary>What an owner holds on a creature besides value and AI layers. Native releases these without saying
    /// whether there was one, so they are recorded here: <see cref="CreatureRef.Reset"/> drops them, and a Reset that
    /// dropped one changed the creature.</summary>
    [Flags]
    internal enum Hold : byte
    {
        Target = 1,
        Attack = 2,
        Ready = 4,
        AiOff = 8,
    }

    private static readonly Dictionary<(ulong Owner, uint Entity), (Hold Flags, long TargetUntil)> Holds = new();

    /// <summary>The owner placed (<paramref name="on"/>) or let go of a hold. For a target, <paramref name="seconds"/> is
    /// how long it is held.</summary>
    internal static void Held(OwnerKey owner, EntityId entity, Hold hold, bool on, double seconds = 0)
    {
        var key = (owner.Native, entity.Value);
        lock (Holds)
        {
            // a creature holds one preferred target, the newest owner's (native replaces the holder): the others no longer have it
            if (hold == Hold.Target && on)
                foreach (var other in Holds.Keys.Where(k => k.Entity == entity.Value && k.Owner != owner.Native).ToList())
                {
                    var o = Holds[other];
                    var left = o.Flags & ~Hold.Target;
                    if (left == 0) Holds.Remove(other);
                    else Holds[other] = (left, o.TargetUntil);
                }
            Holds.TryGetValue(key, out var h);
            var flags = on ? h.Flags | hold : h.Flags & ~hold;
            var until = hold == Hold.Target && on ? Environment.TickCount64 + HoldMilliseconds(seconds) : h.TargetUntil;
            if (flags == 0) Holds.Remove(key);
            else Holds[key] = (flags, until);
        }
    }

    // As native holds it (rules.cpp target_prefer_api): NaN holds no time, an endless or huge hold 30 years (until it is let
    // go). Without the cap the cast saturates and the sum with the clock wraps into the past.
    private const double LongestHoldSeconds = 30.0 * 365 * 24 * 3600;

    private static long HoldMilliseconds(double seconds) => (long)((seconds > 0 ? Math.Min(seconds, LongestHoldSeconds) : 0) * 1000);

    /// <summary>Forgets the owner's holds on the creature and returns those still in effect (a target held for seconds
    /// that have passed is not).</summary>
    internal static Hold DropHolds(OwnerKey owner, EntityId entity)
    {
        lock (Holds)
        {
            if (!Holds.Remove((owner.Native, entity.Value), out var h)) return 0;
            return h.TargetUntil < Environment.TickCount64 ? h.Flags & ~Hold.Target : h.Flags;
        }
    }

    /// <summary>The owner is released (native drops all of its holds).</summary>
    internal static void ForgetHolds(ulong owner)
    {
        lock (Holds)
            foreach (var k in Holds.Keys.Where(k => k.Owner == owner).ToList())
                Holds.Remove(k);
    }

    // "Unavailable" from a per-creature call stays a plain NotSupportedException: it means "this entity lacks that
    // component" as often as "this build cannot do it", so it names no capability.
    internal static void Check(int rc, string what)
    {
        if (rc == CreaturesNative.Ok) return;
        if (rc == CreaturesNative.WrongThread) throw new InvalidOperationException($"{what}: {CreaturesNative.Describe(rc)}");
        if (rc == CreaturesNative.InvalidArgument) throw new ArgumentException($"{what}: {CreaturesNative.Describe(rc)}");
        if (rc == CreaturesNative.NotFound) throw new KeyNotFoundException($"{what}: {CreaturesNative.Describe(rc)}");
        throw new NotSupportedException($"{what}: {CreaturesNative.Describe(rc)}");
    }

    // ------------------------------------------------------------------------------------------------ events ----

    private static int _listening;

    [ModuleInitializer]
    internal static void ModuleInit() => EnsureListener();

    internal static void EnsureListener()
    {
        if (Volatile.Read(ref _listening) != 0) return;
        var t = CreaturesNative.T;
        if (t == null) return;
        if (Interlocked.Exchange(ref _listening, 1) != 0) return;
        t->SetListener(&OnEvents, null);
        OwnedEntityRuntime.AuthoredCreature = id => Template(id) is
            { IsLoaded: true, IsRuntime: true, Kind: CreatureKind.Animal or CreatureKind.Wildlife or CreatureKind.Enemy };
        ContentLink.Register();
    }

    private static uint Interest()
    {
        uint m = 0;
        if (Events.HasSubscribers<CreatureStateEvent>()) m |= CreaturesNative.Mask(CreaturesNative.EvState);
        if (Events.HasSubscribers<CreatureTargetEvent>()) m |= CreaturesNative.Mask(CreaturesNative.EvTarget);
        return m;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint OnEvents(CreaturesNative.Event* evs, uint count, void* user)
    {
        try
        {
            for (uint i = 0; i < count; i++)
            {
                ref var e = ref evs[i];
                switch (e.Kind)
                {
                    case CreaturesNative.EvState when Events.HasSubscribers<CreatureStateEvent>():
                        Events.Post(new CreatureStateEvent(new EntityId(e.Entity), (EnemyState)e.From, (EnemyState)e.To,
                            (StateCondition)e.Condition, e.Step));
                        break;
                    case CreaturesNative.EvTarget when Events.HasSubscribers<CreatureTargetEvent>():
                        Events.Post(new CreatureTargetEvent(new EntityId(e.Entity), new EntityId(e.Target),
                            new EntityId(e.Previous), (EnemyState)e.To, e.Step));
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Backend.Current.Log(0, LogLevel.Error, "Kiln.Creatures: event delivery failed: " + ex.Message);
        }
        try
        {
            CreatureVariants.ResolvePending();
            CreatureVariants.UpdateGatedRules();
        }
        catch (Exception ex) { Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: spawn rules: " + ex.Message); }
        try { Villagers.Pump(); }
        catch (Exception ex) { Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: villagers: " + ex.Message); }
        try { Guarding.Pump(); }
        catch (Exception ex) { Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: guard orders: " + ex.Message); }
        try { VillagerDowning.Pump(); }  // villager combat (since 0.2.0-dev.31.33): downed villagers' policies
        catch (Exception ex) { Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: downed villagers: " + ex.Message); }
        try { VillagerCombat.Fights.Pump(); }  // villager combat (since 0.2.0-dev.31.33): escorts, posts, watches, downings
        catch (Exception ex) { Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: villager combat: " + ex.Message); }
        try { RulePump.Pump(); }
        catch (Exception ex) { Backend.Current.Log(0, LogLevel.Warn, "Kiln.Creatures: rules: " + ex.Message); }
        return Interest();
    }
}
