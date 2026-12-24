// SPDX-License-Identifier: MIT
// The /creature commands (admins). Kiln registers /creature automatically from the first service tick (owner "kiln",
// permission node kiln.command.creature, Admin) so solo hosts, co-op players, and dedicated servers have it out of the
// box. A mod that also calls CreatureAdminCommands.Register() shares Kiln's registration, and disposing or unloading
// that mod never removes /creature. What the commands change on creatures is a layer of the command's own owner, not
// of a mod: /creature reset drops it on one creature.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Kiln;

/// <summary>The <c>/creature</c> command tree (admins only; permission node <c>kiln.command.creature</c>).</summary>
public static class CreatureAdminCommands
{
    private static readonly string[] Fields =
        ["level", "faction", "scale", "xp", "speed", "damage", "home", "loot-labels", "loot-slots", "loot-off", "feature-on",
         "feature-off", "arsenal", "health", "max-health", "min-health", "invulnerable"];

    /// <summary>Who owns the layers, AI overrides, attack overrides and guard orders the commands make.</summary>
    internal static readonly Creatures.OwnerKey Owner = Creatures.OwnerKey.Named("kiln.creatures:command");

    /// <summary>Asks for <c>/creature</c> on behalf of the calling mod. Kiln holds a built-in registration from the first
    /// service tick, so mod calls share the same command and their dispose or unload leaves <c>/creature</c> active.</summary>
    public static CommandRegistration Register() =>
        Commands.RegisterShared("creature", Tree, CommandPermission.Admin, "Kiln creatures (kiln.creatures)", Released);

    internal static void Start()
    {
        try
        {
            BuiltInHolder.Ensure();
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or InvalidOperationException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.creatures: /creature is not available: {e.Message}");
        }
    }

    private const int TestedSpawnCount = 100;

    private static class BuiltInHolder
    {
        private static readonly object Gate = new();
        private static int _generation = -1;
        internal static CommandRegistration? Registration { get; private set; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Ensure()
        {
            lock (Gate)
            {
                var gen = ServiceTick.Generation;
                if (Registration is not null && ReferenceEquals(Commands.Find("creature"), Registration.Info))
                {
                    _generation = gen;
                    return;
                }
                var outer = ModContext.CurrentMod;
                ModContext.CurrentMod = null;
                try
                {
                    using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                    Registration = Register();
                    Chat.EnsureSubscribedFor("creature");
                    _generation = gen;
                }
                finally { ModContext.CurrentMod = outer; }
            }
        }
    }

    // Called only if every registration on /creature (including Kiln's built-in hold) is released.
    private static unsafe void Released()
    {
        HealthFloors.ClearAll();
        Guarding.Retire(Owner);
        Creatures.ForgetHolds(Owner.Native);
        var t = CreaturesNative.T;
        if (t != null) t->ReleaseOwner(Owner.Native);
    }

    private static CreatureRef Of(EntityId e) => new(e, Owner);

    private static LiteralNode Tree()
    {
        var root = Commands.Literal("creature").Describe("creatures: inspect, change, variants, AI, commands")
            .Executes(StatusCmd)
            .Then(Commands.Literal("status").Describe("what kiln.creatures can do here").Executes(StatusCmd))
            .Then(Commands.Literal("near").Describe("creatures near you (or x y z), radius in metres")
                .Executes(Near)
                .Then(Commands.Argument("radius", Arg.Double(1, 2000)).Executes(Near)
                    .Then(Commands.Argument("at", Arg.Position()).Executes(Near))))
            .Then(Commands.Literal("inspect").Describe("everything about one creature")
                .Then(Commands.Argument("entity", Arg.Entity()).Executes(Inspect)))
            .Then(Commands.Literal("set").Describe("changes a value: " + string.Join(", ", Fields) + ", resist:<kind>")
                .Then(Commands.Argument("entity", Arg.Entity())
                    .Then(Commands.Argument("field", Arg.Word())
                        .Then(Commands.Argument("value", Arg.Greedy()).Executes(Set)))))
            .Then(Commands.Literal("ai").Describe("reads or sets a private AI setting (path, e.g. aggroSetup.viewRange)")
                .Then(Commands.Argument("entity", Arg.Entity())
                    .Then(Commands.Argument("path", Arg.Word()).Executes(AiGet)
                        .Then(Commands.Argument("value", Arg.Greedy()).Executes(AiSet)))))
            .Then(Commands.Literal("reset").Describe("drops what /creature changed on a creature")
                .Then(Commands.Argument("entity", Arg.Entity()).Executes(Reset)))
            .Then(Commands.Literal("spawn").Describe("spawns a variant or template at you, a player, or x y z")
                .Then(Commands.Argument("template", Arg.SuggestString(SuggestTemplates)).Describe("variant id, template name, display name, or GUID").Executes(SpawnCmd)
                    .Then(Commands.Argument("count", Arg.Int()).Describe($"how many to spawn (1 or more; tested up to {TestedSpawnCount})").Executes(SpawnCmd)
                        .Then(Commands.Argument("player", Arg.SuggestString(SuggestPlayers)).Describe("online player name, SteamID64, #entityId, or @s").Executes(SpawnCmd))
                        .Then(Commands.Argument("at", Arg.Position()).Describe("world position x y z").Executes(SpawnCmd)))
                    .Then(Commands.Argument("player", Arg.SuggestString(SuggestPlayers)).Describe("online player name, SteamID64, #entityId, or @s").Executes(SpawnCmd))
                    .Then(Commands.Argument("at", Arg.Position()).Describe("world position x y z").Executes(SpawnCmd))))
            .Then(Commands.Literal("dummy").Describe("spawns a training dummy with AI and damage off, refills and survives lethal damage")
                .Then(Commands.Argument("template", Arg.SuggestString(SuggestTemplates)).Describe("variant id, template name, display name, or GUID").Executes(DummyCmd)
                    .Then(Commands.Argument("count", Arg.Int()).Describe($"how many to spawn (1 or more; tested up to {TestedSpawnCount})").Executes(DummyCmd)
                        .Then(Commands.Argument("at", Arg.Position()).Describe("world position x y z").Executes(DummyCmd)))
                    .Then(Commands.Argument("at", Arg.Position()).Describe("world position x y z").Executes(DummyCmd))))
            .Then(Commands.Literal("despawn").Describe("removes a creature, the corpses near you (dead), or the creatures commands and mods spawned near you (spawned); never players")
                .Then(Commands.Literal("dead").Executes(DespawnCmd)
                    .Then(Commands.Argument("radius", Arg.Double(1, 2000)).Executes(DespawnCmd)
                        .Then(Commands.Argument("at", Arg.Position()).Executes(DespawnCmd))))
                .Then(Commands.Literal("spawned").Executes(DespawnCmd)
                    .Then(Commands.Argument("radius", Arg.Double(1, 2000)).Executes(DespawnCmd)
                        .Then(Commands.Argument("at", Arg.Position()).Executes(DespawnCmd))))
                .Then(Commands.Argument("entity", Arg.Entity()).Executes(DespawnCmd)))
            .Then(Commands.Literal("variants").Describe("registered variants and spawn rules").Executes(Variants))
            .Then(Commands.Literal("catalog").Describe("creature templates matching a filter")
                .Then(Commands.Argument("filter", Arg.Word()).Executes(Catalog)))
            .Then(Commands.Literal("cmd").Describe("attack <target> | guard [target] [eventonly|nocatchup|nodefend] | stopguard <target> | stay | heal | moveto x y z")
                .Then(Commands.Argument("entity", Arg.Entity())
                    .Then(Commands.Argument("action", Arg.Choice("attack", "guard", "stopguard", "stay", "heal", "moveto"))
                        .Executes(Cmd)
                        .Then(Commands.Argument("rest", Arg.Greedy()).Executes(Cmd)))))
            .Then(Commands.Literal("watch").Describe("logs a creature's AI state, path walker and guard order every 0.4 s (seconds, 0 = stop)")
                .Then(Commands.Argument("entity", Arg.Entity()).Executes(WatchCmd)
                    .Then(Commands.Argument("seconds", Arg.Double(0, 3600)).Executes(WatchCmd))))
            .Then(Commands.Literal("ready").Describe("lab only: holds a creature ready for gameplay (on/off)")
                .Then(Commands.Argument("entity", Arg.Entity())
                    .Then(Commands.Argument("on", Arg.Bool()).Executes(Ready))))
            .Then(Commands.Literal("rules").Describe("rules and arsenals: what resolved, what ran; with an entity, its arsenal")
                .Executes(RulesCmd)
                .Then(Commands.Argument("entity", Arg.Entity()).Executes(RulesCmd)))
            .Then(Commands.Literal("attack").Describe("overrides a creature's attack: force <index> | allow <i,j,...> | natural | clear")
                .Then(Commands.Argument("entity", Arg.Entity())
                    .Then(Commands.Argument("how", Arg.Choice("force", "allow", "natural", "clear")).Executes(AttackCmd)
                        .Then(Commands.Argument("which", Arg.Word()).Executes(AttackCmd)))))
            .Then(Commands.Literal("aiswitch").Describe("turns a creature's AI off or on: the body keeps running, decisions stop")
                .Then(Commands.Argument("entity", Arg.Entity())
                    .Then(Commands.Argument("on", Arg.Bool()).Executes(AiSwitchCmd))))
            .Then(Commands.Literal("target").Describe("makes another entity the creature's combat target")
                .Then(Commands.Argument("entity", Arg.Entity())
                    .Then(Commands.Argument("target", Arg.Entity()).Executes(TargetCmd))))
            .Then(Commands.Literal("animals").Describe("tamed animals and pets: their needs, beds and searches; reset one; automatic repair")
                .Executes(AnimalsCmd)
                .Then(Commands.Literal("reset").Describe("what picking the animal up and putting it down does to its searches and links")
                    .Then(Commands.Argument("entity", Arg.Entity()).Executes(AnimalResetCmd)))
                .Then(Commands.Literal("autorepair").Describe("on [seconds] | off: reset every animal whose feeder search is stuck that long (default 60)")
                    .Executes(AutoRepairCmd)
                    .Then(Commands.Argument("on", Arg.Bool()).Executes(AutoRepairCmd)
                        .Then(Commands.Argument("seconds", Arg.Double()).Executes(AutoRepairCmd)))));
        return root;
    }

    private static void Require()
    {
        if (!Creatures.Available) throw new CommandException("kiln.creatures is not available on this server");
    }

    private static WorldPosition Here(CommandContext c)
    {
        if (c.TryGet<WorldPosition>("at", out var at)) return at;
        if (!c.Source.Player.IsNone && TryGetPlayerLocation(c.Source.Player, null, out var p, out _)) return p;
        throw new CommandException("give a position (x y z): the console has none");
    }

    private static void StatusCmd(CommandContext c)
    {
        var s = Creatures.Status ?? throw new CommandException("kiln.creatures is not available on this server");
        c.Reply($"kiln.creatures: slots {On(s.Slots)}, AI hooks {On(s.AiHooks)}, reflection {On(s.Reflection)}, commands {On(s.Commands)}, " +
                $"marks {On(s.Marks)}, arsenals {s.ArsenalCount}; catalog {s.Catalog} ({s.CatalogLoaded} loaded); " +
                $"{s.Entities} creatures changed ({s.Layers} layers, {s.PrivateCopies} private copies); " +
                $"{CreatureVariants.All.Count} variants, {CreatureVariants.SpawnRules.Count} spawn rules");
        static string On(bool b) => b ? "on" : "off";
    }

    private static void RulesCmd(CommandContext c)
    {
        Require();
        var s = Arsenals.RulesState ?? throw new CommandException("kiln.creatures is not available on this server");
        if (c.Has("entity"))
        {
            var cr = Of(c.Get<EntityId>("entity"));
            var a = Arsenals.Info(cr.Arsenal) ?? throw new CommandException($"{cr.Entity}: its arsenal {cr.Arsenal} is not in the registry");
            var text = new StringBuilder($"{cr.Entity}: arsenal {a.Id} ({(a.IsKiln ? "Kiln's" : "the game's")}), AI {(cr.AiEnabled ? "on" : "off")}, phase {cr.Phase:x8}");
            foreach (var x in a.Attacks) text.Append($"\n  attack {x.Index}: sequence {x.Sequence} ({RuleIds.Fnv(x.Sequence):x8}), style 0x{x.Style:x}");
            foreach (var r in a.Rules) text.Append($"\n  rule {r.Index}: mode {(RuleMode)r.Mode}, {r.When} condition(s), {r.Actions} action(s)");
            foreach (var p in a.Problems) text.Append($"\n  problem: {p}");
            c.Reply(text.ToString());
            return;
        }
        c.Reply($"rules: writer {On(s.Writer)}, dispatcher {On(s.Dispatcher)} (hooks {On(s.RuleHooks)}), attack overrides {On(s.Attacks)} (hooks {On(s.AttackHooks)}), AI switch {On(s.AiSwitch)}; " +
                $"{s.Arsenals} Kiln arsenals, map {s.MapCount}/{s.MapCapacity}; table {s.Tracked} creatures, {s.Overrides} overrides, {s.AiOff} AI off\n" +
                $"  constraints {s.Constraints} ({s.ConstraintsTrue} true), actions {s.Actions} ({s.ActionsDropped} dropped); selects {s.Selects} (forced {s.SelectsForced}, refused {s.SelectsFiltered}, waited {s.PicksWaiting}); " +
                $"starts {s.Starts} (against an override {s.StartsOffOverride}), follow-ups refused {s.FollowupsRefused}, sequences refused {s.SequencesRefused}");
        static string On(bool b) => b ? "on" : "off";
    }

    private static void AttackCmd(CommandContext c)
    {
        Require();
        var e = c.Get<EntityId>("entity");
        var how = c.Get<string>("how");
        var which = c.GetOrDefault("which", "");
        var a = Of(e).Attacks;
        try
        {
            switch (how)
            {
                case "force":
                    if (!int.TryParse(which, CultureInfo.InvariantCulture, out var i) || i < 0)
                        throw new CommandException("force <attack index>; /creature rules <entity> lists them");
                    a.Force(i);
                    break;
                case "allow":
                    try { a.Allow(which.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray()); }
                    catch (FormatException) { throw new CommandException("allow <i,j,...>"); }
                    break;
                case "natural":
                    a.Natural();
                    break;
                default:
                    a.Clear();
                    break;
            }
        }
        catch (ArgumentOutOfRangeException ex) when (how == "force")
        {
            throw new CommandException($"{e}: its arsenal has no attack {ex.ActualValue}; /creature rules {e} lists them");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or KeyNotFoundException)
        {
            throw new CommandException(ex.Message);
        }
        c.Reply($"{e}: attack override {how} {which}");
    }

    private static void AiSwitchCmd(CommandContext c)
    {
        Require();
        var e = c.Get<EntityId>("entity");
        var cr = Of(e);
        cr.AiEnabled = c.Get<bool>("on");
        c.Reply($"{e}: AI {(cr.AiEnabled ? "on" : "off")}, state {cr.State}");
    }

    private static void TargetCmd(CommandContext c)
    {
        Require();
        var e = c.Get<EntityId>("entity");
        var t = c.Get<EntityId>("target");
        Of(e).PreferTarget(t, 10);
        c.Reply($"{e}: holds {t} as its target for 10 s");
    }

    private static void Near(CommandContext c)
    {
        Require();
        var at = Here(c);
        var r = c.GetOrDefault("radius", 40.0);
        var list = Creatures.Near(at, r);
        if (list.Count == 0)
        {
            c.Reply($"no creatures within {r:0} m of {at}");
            return;
        }
        var sb = new StringBuilder($"{list.Count} creature(s) within {r:0} m of {at}:");
        foreach (var e in list.Take(12))
        {
            var i = Of(e).Inspect();
            if (i is null) continue;
            var d = World.TryGetPosition(e, out var p) ? p.DistanceTo(at) : 0;
            sb.Append($"\n  {e} {i.TemplateName} lvl {i.Level} {i.Faction} {(i.HasAi ? i.State.ToString() : "")} {d:0} m");
        }
        c.Reply(sb.ToString());
    }

    private static void Inspect(CommandContext c)
    {
        Require();
        var e = c.Get<EntityId>("entity");
        var i = Of(e).Inspect() ?? throw new CommandException($"no entity {e}");
        var v = CreatureVariants.Of(e);
        c.Reply($"{e} {i.TemplateName} ({i.Kind}){(v is null ? "" : $" variant {v.Id}")}: level {i.Level}/{i.LevelMax}, " +
                $"health {i.Health}/{i.HealthMax}, faction {i.Faction}, scale {i.Scale:0.##}, xp x{i.XpFactor:0.##}, " +
                $"speed x{i.SpeedFactor:0.##}, damage x{i.DamageMultiplier:0.##}" +
                (i.HasAi ? $"\n  AI {i.State}, awareness {i.AwarenessState} {i.Awareness:0.##}, target {i.Target}, guard {i.Guard}, " +
                           $"home {i.Home}, features +{i.EnabledFeatures} -{i.DisabledFeatures}" : "") +
                $"\n  loot {i.LootLabels} slots {i.LootSlotsMin}-{i.LootSlotsMax}{(i.LootDisabled ? " (off)" : "")}; " +
                $"{i.Layers} layer(s), {i.PrivateCopies} private copy(ies){(i.Dead ? ", dead" : "")}{(i.Ready ? ", ready" : "")}" +
                $"{(i.ForcedReady ? " (forced)" : "")}");
    }

    private static void Set(CommandContext c)
    {
        Require();
        var e = c.Get<EntityId>("entity");
        var field = c.Get<string>("field").ToLowerInvariant();
        var value = c.Get<string>("value").Trim();
        var cr = Of(e);
        if (e.IsPlayer && (field is "health" or "max-health" or "min-health" or "invulnerable"))
            throw new CommandException($"{e} is a player: /creature set {field} is for creatures");
        try
        {
            switch (field)
            {
                case "level":
                {
                    cr.Level = int.Parse(value, CultureInfo.InvariantCulture);
                    // the game's enemy_scaling turns the level into health within its update interval, only for a creature
                    // whose template has EnemyScaling: say so, and where the rest is
                    c.Reply($"{e}: level = {value}; health follows the level within a few seconds where the creature's template has the " +
                            "game's enemy scaling (enemies); others keep their health: /creature set <e> max-health <n>");
                    return;
                }
                case "health":
                {
                    var h = Combat.SetHealth(e, int.Parse(value, CultureInfo.InvariantCulture));
                    c.Reply($"{e}: health {h}/{Combat.GetHealth(e)?.Max}");
                    return;
                }
                case "max-health":
                {
                    if (value is "off" or "release")
                    {
                        c.Reply($"{e}: max-health released: {Combat.ReleaseMaxHealth(e)}");
                        return;
                    }
                    var natural = Combat.GetMaxHealth(e);
                    var target = HealthFloors.MaxHealthTarget(value, natural.Ok ? natural.Natural : Combat.GetHealth(e)?.Max ?? 0);
                    var r = Combat.RaiseMaxHealth(e, target);
                    if (!r.Ok) throw new CommandException($"max-health {value}: {r.Reason}");
                    c.Reply($"{e}: max-health at least {target}: {r}" +
                            (target > HealthFloors.TestedMaxHealth ? " (warning: above tested 1,000,000,000)" : "") +
                            (r.Bonus == 0 ? " (its own maximum is already that high: a raise never lowers it)" : ""));
                    return;
                }
                case "min-health":
                {
                    if (value is "off" or "0")
                    {
                        HealthFloors.Clear(e);
                        c.Reply($"{e}: min-health off");
                        return;
                    }
                    var refill = value.EndsWith(" refill", StringComparison.OrdinalIgnoreCase);
                    var min = int.Parse(refill ? value[..^7].Trim() : value, CultureInfo.InvariantCulture);
                    if (min < 1) throw new CommandException("min-health is 1 or more (off: min-health off)");
                    HealthFloors.Set(e, min, refill);
                    c.Reply($"{e}: takes damage but never goes below {min} health{(refill ? ", refilled when it gets low" : "")}");
                    return;
                }
                case "invulnerable":
                {
                    var on = value is "1" or "true" or "on" or "yes";
                    if (!on && value is not ("0" or "false" or "off" or "no")) throw new CommandException("invulnerable on|off");
                    Combat.SetInvulnerable(e, on);
                    c.Reply($"{e}: invulnerable {(on ? "on" : "off")}");
                    return;
                }
                case "faction":
                    cr.Faction = Enum.TryParse<Faction>(value, true, out var f) ? f : throw new CommandException($"unknown faction '{value}'");
                    break;
                case "scale": cr.Scale = F(value); break;
                case "xp": cr.XpFactor = F(value); break;
                case "speed": cr.SpeedFactor = F(value); break;
                case "damage": cr.DamageFactor = F(value); break;
                case "home": cr.Home = Pos(value); break;
                case "loot-labels": cr.Loot.Labels = Guid.Parse(value); break;
                case "loot-slots":
                {
                    var p = value.Split(' ', ',', '-');
                    cr.Loot.Slots = (int.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[^1], CultureInfo.InvariantCulture));
                    break;
                }
                case "loot-off": cr.Loot.Disabled = value is "1" or "true" or "on" or "yes"; break;
                case "feature-on": cr.Features.Enable(Features(value)); break;
                case "feature-off": cr.Features.Disable(Features(value)); break;
                case "arsenal": cr.Arsenal = Guid.Parse(value); break;
                default:
                    if (field.StartsWith("resist:") && Enum.TryParse<DamageKind>(field[7..], true, out var k))
                    {
                        cr.Resistance[k] = F(value);
                        break;
                    }
                    throw new CommandException($"unknown field '{field}' ({string.Join(", ", Fields)}, resist:<kind>)");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException or KeyNotFoundException or OverflowException
                                       or KilnUnavailableException)
        {
            throw new CommandException(ex.Message);
        }
        c.Reply($"{e}: {field} = {value}");
    }

    private static float F(string s) => float.Parse(s, CultureInfo.InvariantCulture);

    private static WorldPosition Pos(string s)
    {
        var p = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length != 3) throw new CommandException("give x y z");
        return new WorldPosition(double.Parse(p[0], CultureInfo.InvariantCulture), double.Parse(p[1], CultureInfo.InvariantCulture),
            double.Parse(p[2], CultureInfo.InvariantCulture));
    }

    private static EnemyFeatures Features(string s)
    {
        EnemyFeatures r = 0;
        foreach (var n in s.Split([' ', ',', '|'], StringSplitOptions.RemoveEmptyEntries))
            r |= Enum.TryParse<EnemyFeatures>(n, true, out var f) && f != 0 ? f : throw new CommandException($"unknown feature '{n}'");
        return r;
    }

    private static void AiGet(CommandContext c)
    {
        Require();
        var e = c.Get<EntityId>("entity");
        var path = c.Get<string>("path");
        try
        {
            var v = Of(e).Ai.Get(path, out var priv);
            c.Reply($"{e} {path} = {v}{(priv ? " (private copy)" : " (template)")}");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or KeyNotFoundException)
        {
            throw new CommandException(ex.Message);
        }
    }

    private static void AiSet(CommandContext c)
    {
        Require();
        var e = c.Get<EntityId>("entity");
        var path = c.Get<string>("path");
        var value = c.Get<string>("value").Trim();
        try
        {
            var ai = Of(e).Ai;
            ai.Set(path, value);
            c.Reply($"{e} {path} = {ai.Get(path)} (private copy)");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or KeyNotFoundException)
        {
            throw new CommandException(ex.Message);
        }
    }

    // ---- /creature animals (Animals, since 0.2.0-dev.32.37) ----

    private static IDisposable? _autoRepair;  // the command's own AutoRepair request (until off or a restart)

    private static void AnimalsCmd(CommandContext c)
    {
        var all = Animals.List();
        var sb = new StringBuilder($"{all.Count} tamed animal(s); autorepair {(Animals.AutoRepairAfter is { } a ? $"on ({a.TotalSeconds:0} s)" : "off")}, " +
                                   $"{AnimalRuntime.AutoRepaired} auto reset(s)");
        foreach (var x in all.Take(25))
        {
            sb.Append($"\n{x.Entity} {x.DisplayName}");
            if (x.KindName.Length > 0 && x.KindName != x.DisplayName) sb.Append($" ({x.KindName})");
            sb.Append($": needs {x.Needs}, bed {(x.HasBed ? x.Bed.ToString() : "none")}, " +
                      $"feeders {x.Feeders.Count}, search {x.FeederSearch}, state {x.State}");
        }
        if (all.Count > 25) sb.Append($"\n... and {all.Count - 25} more");
        c.Reply(sb.ToString());
    }

    private static void AnimalResetCmd(CommandContext c)
    {
        var e = c.Get<EntityId>("entity");
        Animals.Reset(e).ContinueWith(t => Backend.Current.Log(0, t.IsCompletedSuccessfully && t.Result.Ok ? LogLevel.Info : LogLevel.Warn,
            $"kiln.creatures: /creature animals reset {e}: {(t.IsCompletedSuccessfully ? t.Result.Ok ? "done" : t.Result.Reason : t.Exception?.GetBaseException().Message)}"),
            TaskScheduler.Default);
        c.Reply($"{e}: reset started (the answer goes to kiln.log)");
    }

    private static void AutoRepairCmd(CommandContext c)
    {
        if (!c.TryGet<bool>("on", out var on))
        {
            c.Reply($"autorepair {(Animals.AutoRepairAfter is { } a ? $"on ({a.TotalSeconds:0} s)" : "off")}, {AnimalRuntime.AutoRepaired} auto reset(s)");
            return;
        }
        _autoRepair?.Dispose();
        _autoRepair = null;
        if (on)
        {
            var seconds = c.TryGet<double>("seconds", out var s) ? s : 60;
            if (!double.IsFinite(seconds) || seconds <= 0)
                throw new CommandException("seconds must be finite and greater than zero");
            if (seconds >= TimeSpan.MaxValue.TotalSeconds) throw new CommandException("that is longer than a timer can hold");
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // the command's own, not the mod that registered /creature
            try { _autoRepair = Animals.AutoRepair(TimeSpan.FromSeconds(seconds)); }
            finally { ModContext.CurrentMod = outer; }
        }
        c.Reply($"autorepair {(Animals.AutoRepairAfter is { } a2 ? $"on ({a2.TotalSeconds:0} s)" : "off")}");
    }

    private static void Reset(CommandContext c)
    {
        Require();
        var e = c.Get<EntityId>("entity");
        var health = HealthFloors.Reset(e);
        c.Reply($"{e}: {Of(e).Reset()} change(s) dropped{health}");
    }

    private static void SpawnCmd(CommandContext c)
    {
        var (spawned, label, nearPlayer, targetDesc) = SpawnCore(c);
        if (spawned.Count == 1)
        {
            c.Reply(nearPlayer
                ? $"spawned {label} as {spawned[0]} near {targetDesc}"
                : $"spawned {label} as {spawned[0]} at {targetDesc}");
            return;
        }
        c.Reply($"spawned {spawned.Count} x {label} as {FormatEntityList(spawned)} {(nearPlayer ? "near" : "at")} {targetDesc}");
    }

    private const double DespawnRadius = 30;

    /// <summary>Creatures of the catalog within the radius, the dead too: a corpse keeps its Health but not what
    /// <see cref="Creatures.Near"/> looks for (lab: a killed Vukah was not in it).</summary>
    private static List<EntityId> CreaturesWithHealthNear(WorldPosition at, double r)
    {
        var found = new List<EntityId>();
        foreach (var e in World.Find("Health"))
        {
            if (e.IsPlayer || !World.TryGetPosition(e, out var p) || p.DistanceTo(at) > r) continue;
            if (!IsCatalogCreature(Kiln.Spawn.Inspect(e)?.Template)) continue;
            found.Add(e);
        }
        return found;
    }

    /// <summary>Whether a template is a creature or NPC of the catalog (a weak spot is no creature): what /creature despawn
    /// may remove, as opposed to the items, props and buildings that Spawn also tracks.</summary>
    private static bool IsCatalogCreature(Guid? template) =>
        template is { } g && Creatures.Template(g) is { } t && !t.Flags.HasFlag(CreatureFlags.Weakspot);

    /// <summary>/creature despawn &lt;entity&gt; | dead [radius] [x y z] | spawned [radius] [x y z]: through Spawn.Destroy, never a player.</summary>
    private static void DespawnCmd(CommandContext c)
    {
        if (c.TryGet<EntityId>("entity", out var one))
        {
            if (one.IsPlayer) throw new CommandException($"{one} is a player: /creature despawn never removes players");
            Require();
            if (Kiln.Spawn.Inspect(one) is not { } info) throw new CommandException($"{one} does not exist");
            if (!IsCatalogCreature(info.Template)) throw new CommandException($"{one} is not a creature: /creature despawn removes creatures only");
            c.Reply(Kiln.Spawn.Destroy(one) ? $"{one} removed" : $"{one} does not exist");
            return;
        }
        var spawned = c.Args.Any(a => a.Equals("spawned", StringComparison.OrdinalIgnoreCase));
        var at = Here(c);
        var r = c.GetOrDefault("radius", DespawnRadius);
        List<EntityId> pick;
        if (spawned)
        {
            pick = Despawn.Spawned(Kiln.Spawn.Tracked.Select(t => (t.Entity, t.IsLive, t.Position, IsCatalogCreature(t.Template))), at, r);
        }
        else
        {
            Require();
            pick = Despawn.Dead(CreaturesWithHealthNear(at, r).Select(e => (e, Combat.GetHealth(e))));
        }
        var removed = pick.Count(e => !e.IsPlayer && Kiln.Spawn.Destroy(e));
        c.Reply($"{removed} {(spawned ? "spawned creature(s)" : "corpse(s)")} removed within {r:0} m of {at}");
    }

    /// <summary>/creature dummy: spawned as /creature spawn, then AI off, no damage dealt, and a health floor of 1 that refills.</summary>
    private static void DummyCmd(CommandContext c)
    {
        Require();
        HealthFloors.RequireDummy();
        var (spawned, label, nearPlayer, targetDesc) = SpawnCore(c, dummy: true);
        c.Reply($"dummy {label}: {FormatEntityList(spawned)} {(nearPlayer ? "near" : "at")} {targetDesc}: AI off, deals no damage, refills and survives lethal damage");
    }

    private static (List<EntityId> Spawned, string Label, bool NearPlayer, string TargetDesc) SpawnCore(CommandContext c, bool dummy = false)
    {
        var what = c.Get<string>("template");
        var count = c.TryGet<int>("count", out var n) ? n : 1;
        if (count < 1) throw new CommandException($"count must be at least 1 (got {count})");
        if (count > TestedSpawnCount)
        {
            var warning = $"spawning {count} creatures exceeds the tested {TestedSpawnCount} per command and may lag the server";
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.creatures: /creature: {warning}");
            c.Reply($"warning: {warning}");
        }
        if (!Spawn.Available)
            throw new CommandException(!Creatures.Available
                ? "kiln.creatures and kiln.spawn are not available on this server"
                : "kiln.spawn is not available on this server");

        var resolved = ResolveSpawnWhat(what);
        if (resolved.NeedsCreatures && !Creatures.Available)
            throw new CommandException("kiln.creatures is not available on this server (cannot apply creature variant)");

        WorldPosition anchor;
        float? anchorYaw = null;
        bool nearPlayer;
        string targetDesc;

        if (c.TryGet<WorldPosition>("at", out var at))
        {
            anchor = at;
            nearPlayer = false;
            targetDesc = at.ToString();
        }
        else if (c.TryGet<string>("player", out var playerSpec))
        {
            if (string.Equals(playerSpec, "@s", StringComparison.OrdinalIgnoreCase))
            {
                if (c.Source.Player.IsNone)
                    throw new CommandException(c.Source.Kind == CommandSourceKind.Console
                        ? "console has no @s player"
                        : $"'{c.Source.Name}' has no @s player");
                Player? self = null;
                if (TryIsPlayersAvailable())
                {
                    try
                    {
                        self = Players.All.FirstOrDefault(p => p.Entity == c.Source.Player)
                               ?? throw new CommandException("calling player is no longer in game");
                    }
                    catch (KilnUnavailableException) { }
                }
                if (!TryGetPlayerLocation(c.Source.Player, self, out anchor, out anchorYaw))
                    throw new CommandException($"position of '{self?.Name ?? c.Source.Name}' is currently unknown (give x y z)");
                nearPlayer = true;
                targetDesc = $"{self?.Name ?? c.Source.Name} ({anchor})";
            }
            else
            {
                var target = ResolvePlayer(playerSpec);
                if (!TryGetPlayerLocation(target.Entity, target, out anchor, out anchorYaw))
                    throw new CommandException($"position of player '{target.Name}' is currently unknown (give x y z)");
                nearPlayer = true;
                targetDesc = $"{target.Name} ({anchor})";
            }
        }
        else if (!c.Source.Player.IsNone)
        {
            Player? self = null;
            if (TryIsPlayersAvailable())
                try { self = Players.Find(c.Source.Player); }
                catch (KilnUnavailableException) { }
            if (!TryGetPlayerLocation(c.Source.Player, self, out anchor, out anchorYaw))
                throw new CommandException($"position of '{c.Source.Name}' is currently unknown (give [player] or x y z)");
            nearPlayer = true;
            targetDesc = $"{self?.Name ?? c.Source.Name} ({anchor})";
        }
        else
        {
            throw new CommandException(c.Source.Kind == CommandSourceKind.Console
                ? "give [player] or <x y z>: the console has no position"
                : $"give [player] or <x y z>: '{c.Source.Name}' has no position");
        }

        var spawned = new List<EntityId>(Math.Min(count, 16));
        var opts = new CreatureSpawnOptions { Tag = "admin", DespawnOnUnload = false };
        for (var i = 0; i < count; i++)
        {
            var (pos, yaw) = ComputeSpawnSlot(anchor, anchorYaw, i, count, nearPlayer);
            string? error = null;
            EntityId id = EntityId.None;
            EntityRef body = default;
            try
            {
                var t = Creatures.Spawn(resolved.Target, pos, yaw, opts);
                if (t.IsFaulted)
                    error = t.Exception?.InnerException?.Message ?? "spawn failed";
                else if (t.IsCanceled)
                    error = "spawn was canceled";
                else if (!t.IsCompleted)
                    error = "spawn did not complete on this tick";
                else
                    id = t.Result;
                if (dummy && error is null)
                {
                    // Finish each one before the next spawn. If a later spawn fails the earlier ones are still dummies.
                    body = EntityRef.Of(id);
                    if (!body.HasSerial) throw new InvalidOperationException($"no spawn serial for dummy {id}");
                    var cr = Of(id);
                    cr.AiEnabled = false;
                    if (!body.IsAlive) throw new InvalidOperationException($"dummy {id} is gone");
                    cr.DamageFactor = 0;
                    if (!body.IsAlive) throw new InvalidOperationException($"dummy {id} is gone");
                    HealthFloors.SetDummy(body);
                }
            }
            catch (Exception ex) when (ex is SpawnException or NotSupportedException or ArgumentException or InvalidOperationException)
            {
                error = ex.Message;
                if (dummy && !id.IsNone && !id.IsPlayer)
                {
                    try
                    {
                        if (!body.HasSerial || !Spawn.DestroyIfAlive(body)) error += $" (incomplete dummy {id} gone or identity unavailable)";
                    }
                    catch (Exception cleanup) when (cleanup is SpawnException or NotSupportedException or InvalidOperationException)
                    {
                        error += $" (could not remove incomplete dummy {id}: {cleanup.Message})";
                    }
                }
            }
            if (error is not null)
            {
                if (spawned.Count == 0)
                    throw new CommandException(error);
                throw new CommandException($"spawned {spawned.Count} of {count} x {resolved.Label} ({FormatEntityList(spawned)}) before failing: {error}");
            }
            spawned.Add(id);
        }
        return (spawned, resolved.Label, nearPlayer, targetDesc);
    }

    private static string FormatEntityList(IReadOnlyList<EntityId> ids) =>
        ids.Count <= 10
            ? string.Join(", ", ids)
            : string.Join(", ", ids.Take(10)) + $", ... ({ids.Count} total)";

    private static IEnumerable<string> SuggestTemplates(string prefix, CommandSource _)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var v in CreatureVariants.All)
            if (!string.IsNullOrWhiteSpace(v.Id) && seen.Add(v.Id))
                names.Add(v.Id);

        TryAddCreaturesTemplates(names, seen);
        TryAddSpawnTemplates(names, seen);

        names.Sort(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(prefix)) return names;

        var starts = names.Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (starts.Count > 0) return starts;
        return names.Where(n => n.Contains(prefix, StringComparison.OrdinalIgnoreCase));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TryAddCreaturesTemplates(List<string> names, HashSet<string> seen)
    {
        try
        {
            if (!Creatures.Available) return;
            foreach (var t in Creatures.Templates)
                if (!string.IsNullOrWhiteSpace(t.Name) && seen.Add(t.Name))
                    names.Add(t.Name);
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException or FileNotFoundException or FileLoadException or TypeLoadException) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TryAddSpawnTemplates(List<string> names, HashSet<string> seen)
    {
        try
        {
            if (!Spawn.Available) return;
            var all = Spawn.Templates;
            var anyTyped = all.Any(t => t.Kind != TemplateKind.Unknown);
            foreach (var t in all)
                if ((!anyTyped || t.Kind == TemplateKind.Creature) && !string.IsNullOrWhiteSpace(t.Name) && seen.Add(t.Name))
                    names.Add(t.Name);
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException or FileNotFoundException or FileLoadException or TypeLoadException) { }
    }

    private static IEnumerable<string> SuggestPlayers(string prefix, CommandSource source)
    {
        var names = new List<string>();
        TryAddPlayerNames(names);
        names.Sort(StringComparer.OrdinalIgnoreCase);
        if (!source.Player.IsNone) names.Add("@s");
        if (string.IsNullOrEmpty(prefix)) return names;

        var starts = names.Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (starts.Count > 0) return starts;
        return names.Where(n => n.Contains(prefix, StringComparison.OrdinalIgnoreCase));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TryAddPlayerNames(List<string> names)
    {
        try
        {
            if (!Players.Available) return;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Players.All)
                if (!string.IsNullOrWhiteSpace(p.Name) && seen.Add(p.Name))
                    names.Add(p.Name);
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException or FileNotFoundException or FileLoadException or TypeLoadException) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryIsPlayersAvailable()
    {
        try { return Players.Available; }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException or FileNotFoundException or FileLoadException or TypeLoadException) { return false; }
    }

    private readonly record struct ResolvedWhat(string Target, string Label, bool NeedsCreatures);

    private static ResolvedWhat ResolveSpawnWhat(string what)
    {
        if (CreatureVariants.EntryOf(what) is { } variant)
            return new(variant.Variant.Id, variant.Variant.Id, VariantHasOverrides(variant.Variant));

        if (Spawn.Available && Spawn.Lookup(what) is { } tpl)
        {
            var name = tpl.Name.Length > 0 ? tpl.Name : tpl.Id != Guid.Empty ? tpl.Id.ToString("D") : what;
            return new(name, name, false);
        }

        if (Creatures.Available)
        {
            Guid.TryParse(what, out var parsedGuid);
            foreach (var ct in Creatures.Templates)
            {
                if (string.Equals(ct.Name, what, StringComparison.OrdinalIgnoreCase) ||
                    (ct.DisplayName.Length > 0 && string.Equals(ct.DisplayName, what, StringComparison.OrdinalIgnoreCase)) ||
                    (parsedGuid != Guid.Empty && ct.Id == parsedGuid))
                {
                    var name = ct.Name.Length > 0 ? ct.Name : ct.Id.ToString("D");
                    return new(name, name, false);
                }
            }
        }

        var suggestions = CloseTemplateMatches(what);
        var hint = suggestions.Count > 0 ? $" (did you mean: {string.Join(", ", suggestions)}?)" : "";
        throw new CommandException($"unknown creature template or variant '{what}'{hint}");
    }

    private static bool VariantHasOverrides(CreatureVariant v) =>
        v.Level is not null || v.Faction is not null || v.Scale is not null || v.XpFactor is not null ||
        v.SpeedFactor is not null || v.DamageFactor is not null || v.Resistances.Count > 0 ||
        v.LootLabels is not null || v.LootSlots is not null || v.LootDisabled is not null ||
        v.EnableFeatures != 0 || v.DisableFeatures != 0 || v.Ai.Count > 0 || v.Persist;

    private static List<string> CloseTemplateMatches(string query)
    {
        var pool = new List<(string Name, string Display)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var v in CreatureVariants.All)
            if (!string.IsNullOrWhiteSpace(v.Id) && seen.Add(v.Id))
                pool.Add((v.Id, v.Name));

        try
        {
            if (Spawn.Available)
            {
                var all = Spawn.Templates;
                var anyTyped = all.Any(t => t.Kind != TemplateKind.Unknown);
                foreach (var t in all)
                    if ((!anyTyped || t.Kind == TemplateKind.Creature) && !string.IsNullOrWhiteSpace(t.Name) && seen.Add(t.Name))
                        pool.Add((t.Name, t.DisplayName));
            }
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { }

        try
        {
            if (Creatures.Available)
                foreach (var t in Creatures.Templates)
                    if (!string.IsNullOrWhiteSpace(t.Name) && seen.Add(t.Name))
                        pool.Add((t.Name, t.DisplayName));
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { }

        var maxDist = Math.Max(3, query.Length / 3);
        var scored = new List<(int Bucket, int Dist, string Name)>();
        foreach (var (name, display) in pool)
        {
            if (name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (display.Length > 0 && display.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                var d = EditDistance(query, name);
                scored.Add((0, d, name));
                continue;
            }

            var dist = EditDistance(query, name);
            if (display.Length > 0) dist = Math.Min(dist, EditDistance(query, display));
            if (dist <= maxDist) scored.Add((1, dist, name));
        }

        return scored
            .OrderBy(x => x.Bucket)
            .ThenBy(x => x.Dist)
            .ThenBy(x => x.Name.Length)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(x => x.Name)
            .ToList();
    }

    private static int EditDistance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        if (Math.Abs(a.Length - b.Length) > 24 && Math.Min(a.Length, b.Length) > 0)
            return Math.Abs(a.Length - b.Length) + 10;

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            var ca = char.ToLowerInvariant(a[i - 1]);
            for (var j = 1; j <= b.Length; j++)
            {
                var cb = char.ToLowerInvariant(b[j - 1]);
                var cost = ca == cb ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length];
    }

    private static Player ResolvePlayer(string spec)
    {
        if (!TryIsPlayersAvailable())
            throw new CommandException("kiln.players is not available on this server");

        IReadOnlyList<Player> online;
        try { online = Players.All; }
        catch (KilnUnavailableException) { throw new CommandException("kiln.players is not available on this server"); }

        if (spec.StartsWith('#'))
        {
            if (!uint.TryParse(spec.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var eid) || eid == 0)
                throw new CommandException($"invalid entity id '{spec}'");
            return online.FirstOrDefault(p => p.Entity.Value == eid)
                   ?? throw new CommandException($"no online player with entity #{eid}");
        }

        var exact = online.Where(p => string.Equals(p.Name, spec, StringComparison.Ordinal)).ToList();
        if (exact.Count == 0)
            exact = online.Where(p => string.Equals(p.Name, spec, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1)
            throw new CommandException($"player '{spec}' is ambiguous ({exact.Count} online: {string.Join(", ", exact.Select(p => $"{p.Name} (#{p.Entity.Value})"))})");

        if (ulong.TryParse(spec, NumberStyles.None, CultureInfo.InvariantCulture, out var num) && num != 0)
        {
            var bySteam = online.Where(p => p.SteamId == num).ToList();
            if (bySteam.Count == 1) return bySteam[0];
            if (bySteam.Count > 1)
                throw new CommandException($"SteamID {num} is ambiguous ({bySteam.Count} online: {string.Join(", ", bySteam.Select(p => $"{p.Name} (#{p.Entity.Value})"))})");
            var byEntity = online.Where(p => p.Entity.Value == num).ToList();
            if (byEntity.Count == 1) return byEntity[0];
        }

        var prefix = online.Where(p => p.Name.StartsWith(spec, StringComparison.OrdinalIgnoreCase)).ToList();
        if (prefix.Count == 1) return prefix[0];
        if (prefix.Count > 1)
            throw new CommandException($"'{spec}' matches {prefix.Count} players: {string.Join(", ", prefix.Select(p => p.Name))}");

        var looksLikeCoord = spec.StartsWith('~') ||
            (double.TryParse(spec, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d));
        if (looksLikeCoord)
            throw new CommandException($"no player '{spec}' is online (for coordinates, give all three: x y z)");

        throw new CommandException($"no player '{spec}' is online");
    }

    private static bool TryGetPlayerLocation(EntityId entity, Player? player, out WorldPosition pos, out float? yawDegrees)
    {
        yawDegrees = null;
        if (World.Available)
        {
            if (World.Transform(entity) is { } tr && IsFinite(tr.Position))
            {
                pos = tr.Position;
                if (double.IsFinite(tr.YawDegrees)) yawDegrees = (float)tr.YawDegrees;
                return true;
            }
            if (World.TryGetPosition(entity, out pos) && IsFinite(pos)) return true;
        }
        if (TryIsPlayersAvailable())
        {
            try
            {
                if (Players.PositionOf(entity) is { } pp && IsFinite(pp))
                {
                    pos = pp;
                    return true;
                }
            }
            catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { }
        }
        if (player?.Position is { } sp && IsFinite(sp))
        {
            pos = sp;
            return true;
        }
        pos = default;
        return false;
    }

    private static bool IsFinite(WorldPosition p) =>
        double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z);

    private static (WorldPosition Position, float Yaw) ComputeSpawnSlot(WorldPosition anchor, float? anchorYaw, int index, int count, bool nearPlayer)
    {
        var validYaw = anchorYaw is { } y && float.IsFinite(y) ? y : (float?)null;
        if (count <= 1)
        {
            if (!nearPlayer) return (anchor, 0f);
            if (validYaw is { } yaw)
            {
                var rad = yaw * (Math.PI / 180.0);
                var pos = new WorldPosition(anchor.X + Math.Sin(rad) * 3.0, anchor.Y, anchor.Z + Math.Cos(rad) * 3.0);
                var face = (float)((yaw + 180.0) % 360.0);
                if (face < 0f) face += 360f;
                return (pos, face);
            }
            return (new WorldPosition(anchor.X, anchor.Y, anchor.Z + 3.0), 180f);
        }

        const int PerRing = 16;
        var ring = index / PerRing;
        var inRing = index % PerRing;
        var ringCount = Math.Max(1, Math.Min(PerRing, count - ring * PerRing));
        var radius = (nearPlayer ? 2.5 : 2.0) + ring * 2.5;
        var baseAngle = validYaw is { } ay ? ay * (Math.PI / 180.0) : 0.0;

        var center = anchor;
        if (nearPlayer && validYaw is { } py)
        {
            var maxRingRadius = 2.5 + ((count - 1) / PerRing) * 2.5;
            var fwdRad = py * (Math.PI / 180.0);
            var dist = maxRingRadius + 2.5;
            center = new WorldPosition(anchor.X + Math.Sin(fwdRad) * dist, anchor.Y, anchor.Z + Math.Cos(fwdRad) * dist);
        }

        var angle = baseAngle + (2.0 * Math.PI * inRing / ringCount);
        var dx = Math.Cos(angle) * radius;
        var dz = Math.Sin(angle) * radius;
        var spawnPos = new WorldPosition(center.X + dx, center.Y, center.Z + dz);
        var lookRad = Math.Atan2(-dx, -dz);
        var yawDeg = (float)(lookRad * (180.0 / Math.PI));
        if (yawDeg < 0f) yawDeg += 360f;
        return (spawnPos, yawDeg);
    }

    private static void Variants(CommandContext c)
    {
        var sb = new StringBuilder($"{CreatureVariants.All.Count} variant(s):");
        foreach (var v in CreatureVariants.All) sb.Append($"\n  {v.Id} = {v.Base}{(v.Level is { } l ? $" lvl {l}" : "")}{(v.Scale is { } s ? $" x{s}" : "")}{(v.Ai.Count > 0 ? $" ai {v.Ai.Count}" : "")}");
        foreach (var r in CreatureVariants.SpawnRules) sb.Append($"\n  rule {r.Template} -> {r.Variant} ({r.Chance:P0}{(r.NightOnly ? ", night" : r.DayOnly ? ", day" : "")})");
        c.Reply(sb.ToString());
    }

    private static void Catalog(CommandContext c)
    {
        var f = c.Get<string>("filter");
        var hits = Creatures.Templates.Where(t => t.Name.Contains(f, StringComparison.OrdinalIgnoreCase) ||
                                                  t.DisplayName.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
        var sb = new StringBuilder($"{hits.Count} template(s):");
        foreach (var t in hits.Take(15)) sb.Append($"\n  {t} {t.Kind} {t.Faction} lvl {t.Level}{(t.IsBoss ? " boss" : "")}");
        c.Reply(sb.ToString());
    }

    private static void Cmd(CommandContext c)
    {
        Require();
        var e = c.Get<EntityId>("entity");
        var action = c.Get<string>("action");
        var rest = c.GetOrDefault("rest", "").Trim();
        var cmd = Of(e).Command;
        EntityId Target()
        {
            if (rest.Length == 0) return c.Source.IsPlayer ? c.Source.Player : throw new CommandException("give a target entity");
            return uint.TryParse(rest, out var id) ? new EntityId(id) : throw new CommandException($"bad target '{rest}'");
        }
        try
        {
            switch (action)
            {
                case "attack": cmd.Attack(Target()); break;
                case "guard":
                {
                    // guard [target] [eventonly] [nocatchup] [nodefend]
                    var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
                    var o = GuardOptions.Default;
                    if (words.Remove("eventonly")) o = GuardOptions.EventOnly;
                    if (words.Remove("nocatchup")) o = o with { CatchUpDistance = 0, StuckSeconds = 0 };
                    if (words.Remove("nodefend")) o = o with { Defend = false, Assist = false };
                    rest = string.Join(' ', words);
                    cmd.Guard(Target(), o);
                    break;
                }
                case "stopguard": cmd.StopGuarding(Target()); break;
                case "stay": cmd.Stay(); break;
                case "heal": cmd.Heal(); break;
                case "moveto": cmd.MoveTo(rest.Length > 0 ? Pos(rest) : Here(c)); break;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or KeyNotFoundException)
        {
            throw new CommandException(ex.Message);
        }
        c.Reply($"{e}: {action} sent");
    }

    private static void WatchCmd(CommandContext c)
    {
        Require();
        var e = c.Get<EntityId>("entity");
        var secs = c.GetOrDefault("seconds", 60.0);
        Guarding.Watch(e, secs);
        c.Reply(secs > 0 ? $"{e}: watched for {secs:0} s (kiln.log: Kiln.Creatures: watch ...)" : $"{e}: watch stopped");
    }

    private static void Ready(CommandContext c)
    {
        Require();
        var e = c.Get<EntityId>("entity");
        try
        {
#pragma warning disable KILNX001 // the lab-only "ready" command
            Of(e).ForceReady(c.Get<bool>("on"));
#pragma warning restore KILNX001
        }
        catch (NotSupportedException)
        {
            throw new CommandException("the readiness switch is lab-only (kiln/data/kiln.creatures/force-ready)");
        }
        c.Reply($"{e}: readiness {(c.Get<bool>("on") ? "forced" : "back to the game")}");
    }
}
