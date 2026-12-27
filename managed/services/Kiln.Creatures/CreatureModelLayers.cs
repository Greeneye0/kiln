// SPDX-License-Identifier: MIT
// CreatureRef.Model (since 0.2.0-dev.33.28): the per-mod layers of a creature's model. The newest set layer wins; Reset
// and unloading drop a mod's. What wins, and the applied variant's id, goes to every player's game through
// kiln.visuals (CreatureModelSync), which also forgets a creature whose body is gone.
namespace Kiln;

internal static class CreatureModelLayers
{
    private readonly record struct Choice(GameModelRef Ref, Guid Model, long Seq);

    private sealed class Entry
    {
        public ulong Serial;       // who the id was when the first layer or variant was set; 0: not known
        public Guid Template;
        public string? Variant;
        public readonly Dictionary<ulong, Choice> Layers = new();
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<uint, Entry> ByEntity = new();
    private static long _seq;

    static CreatureModelLayers()
    {
        CreatureModelSync.ServerReset += Clear;
        CreatureModelSync.CreatureGone += ForgetGone;
    }

    /// <summary>The creature's template and spawn serial now, null when nothing has the id (tests replace it).</summary>
    internal static Func<EntityId, (Guid Template, ulong Serial)?> Identity { get; set; } = static e =>
    {
        if (Spawn.Inspect(e)?.Template is not { } template) return null;
        try { return (template, EntityRef.Of(e) is { IsNone: false } r ? r.Serial : 0ul); }
        catch (KilnUnavailableException) { return (template, 0ul); }
    };

    /// <summary>A template's own model (tests replace it); <see cref="Guid.Empty"/> when it has none.</summary>
    internal static Func<Guid, Guid> OwnModel { get; set; } = static t => Creatures.Template(t)?.Model ?? Guid.Empty;

    internal static GameModelRef Get(EntityId creature)
    {
        var now = Identity(creature) ?? throw Gone(creature);
        lock (Gate)
            if (Live(creature, now) is { } en && Winner(en) is { } w) return w.Ref;
        var own = OwnModel(now.Template);
        return own == Guid.Empty ? GameModelRef.None : GameModelRef.Model(own);
    }

    /// <summary>Sets (with <see cref="GameModelRef.None"/> drops) the owner's layer. True when the owner's layer
    /// changed.</summary>
    internal static bool Set(ulong owner, EntityId creature, GameModelRef model)
    {
        var now = Identity(creature) ?? throw Gone(creature);
        var guid = Guid.Empty;
        if (!model.IsNone)
        {
            CreatureModelSync.Require();
            guid = CreatureModelSync.ModelOf(model);
        }
        lock (Gate)
        {
            var en = Live(creature, now);
            Choice? was = en is not null && en.Layers.TryGetValue(owner, out var c) ? c : null;
            if (model.IsNone ? was is null : was is { } w && w.Ref == model && Winner(en!) == w) return false;
            en ??= ByEntity[creature.Value] = new Entry { Serial = now.Serial, Template = now.Template };
            if (model.IsNone) en.Layers.Remove(owner);
            else en.Layers[owner] = new Choice(model, guid, ++_seq);
            if (Publish(creature, en) is { } why)
            {
                if (was is { } back) en.Layers[owner] = back;
                else en.Layers.Remove(owner);
                Forget(creature, en);
                throw new ArgumentException(why, nameof(model));
            }
            Forget(creature, en);
            return true;
        }
    }

    /// <summary>The variant applied to a creature, told to every player's game with its model.</summary>
    internal static void SetVariant(EntityId creature, string variant)
    {
        // without creature models on this build there is nobody to tell
        if (!CreatureModelSync.Available || Identity(creature) is not { } now) return;
        lock (Gate)
        {
            var en = Live(creature, now) ?? (ByEntity[creature.Value] = new Entry { Serial = now.Serial, Template = now.Template });
            en.Variant = variant;
            if (Publish(creature, en) is not null && en.Layers.Count == 0) ByEntity.Remove(creature.Value);  // the list is full
        }
    }

    /// <summary><see cref="CreatureSpawnOptions.Model"/>: the spawning mod's layer; a refusal is logged.</summary>
    internal static void ApplySpawn(ModContext? mod, EntityId creature, GameModelRef model)
    {
        if (model.IsNone) return;
        if (mod is null)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Creatures: {creature}: a spawn's model needs a calling mod");
            return;
        }
        Creatures.Watch(mod);
        try { Set(mod.Owner, creature, model); }
        catch (Exception e) when (e is ArgumentException or KilnUnavailableException or KeyNotFoundException)
        {
            Backend.Current.Log(mod.Owner, LogLevel.Warn, $"Kiln.Creatures: {creature} spawned with its own model: {e.Message}");
        }
    }

    /// <summary>Drops the owner's layer on one creature: 1 when there was one.</summary>
    internal static int Drop(ulong owner, EntityId creature)
    {
        lock (Gate)
            if (!ByEntity.ContainsKey(creature.Value)) return 0;  // nobody chose a model: no game call
        if (Identity(creature) is not { } now) return 0;
        lock (Gate)
        {
            if (Live(creature, now) is not { } en || !en.Layers.Remove(owner)) return 0;
            Publish(creature, en);
            Forget(creature, en);
            return 1;
        }
    }

    /// <summary>The owner unloads: all of its layers go.</summary>
    internal static void Retire(ulong owner)
    {
        lock (Gate)
            foreach (var (id, en) in ByEntity.ToList())
            {
                if (!en.Layers.Remove(owner)) continue;
                var creature = new EntityId(id);
                if (Identity(creature) is { } now && Live(creature, now) is not null) Publish(creature, en);
                Forget(creature, en);
            }
    }

    /// <summary>Forgets everything (the world changed).</summary>
    internal static void Clear()
    {
        lock (Gate) ByEntity.Clear();
    }

    /// <summary>The creature is gone, and so is its row: a long-running server doesn't keep every creature it ever had.
    /// </summary>
    private static void ForgetGone(EntityId creature, Guid template)
    {
        lock (Gate)
            if (ByEntity.TryGetValue(creature.Value, out var en) && en.Template == template) ByEntity.Remove(creature.Value);
    }

    /// <summary>The creature's entry while the id is still the creature's; another's is dropped (under Gate).</summary>
    private static Entry? Live(EntityId creature, (Guid Template, ulong Serial) now)
    {
        if (!ByEntity.TryGetValue(creature.Value, out var en)) return null;
        if (en.Serial == 0) en.Serial = CreatureModelSync.HeldSerial(creature);
        if (en.Template == now.Template && (en.Serial == 0 || now.Serial == 0 || en.Serial == now.Serial))
        {
            if (en.Serial == 0) en.Serial = now.Serial;
            return en;
        }
        ByEntity.Remove(creature.Value);
        return null;
    }

    private static Choice? Winner(Entry en)
    {
        Choice? best = null;
        foreach (var c in en.Layers.Values)
            if (best is null || c.Seq > best.Value.Seq) best = c;
        return best;
    }

    private static string? Publish(EntityId creature, Entry en) =>
        CreatureModelSync.Publish(creature, en.Template, Winner(en)?.Model ?? Guid.Empty, en.Variant, en.Serial);

    private static void Forget(EntityId creature, Entry en)
    {
        if (en.Layers.Count == 0 && en.Variant is null) ByEntity.Remove(creature.Value);
    }

    private static KeyNotFoundException Gone(EntityId creature) => new($"no creature {creature}: it is gone or has no template");
}
