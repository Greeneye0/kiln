// SPDX-License-Identifier: MIT
// What ability blocks need while the game runs: abilities registered once however often a block is compiled, what a program asks of the server through kiln.Signal (an effect that casts, a
// cast that takes more than the game's one charge), and which talent an ability hangs on in the game's own tree.
namespace Kiln;

internal static class AbilityRuntime
{
    private sealed record Cast(string Ability, string? Item, int Took, int More);

    // Kiln's own kiln.Signal tag spaces, 15 bits each: casts, charges taken, cleanses by tag (all spaces: SignalTags)
    private const uint CastBit = SignalTags.Cast, TakeBit = SignalTags.Take, CleanseBit = SignalTags.Cleanse;  // kiln-game-value: not a game value: Kiln's own signal tags
    private static readonly object Gate = new();
    private static readonly Dictionary<string, AbilityHandle> Handles = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<uint, Cast> Casts = new();
    private static readonly Dictionary<uint, (string Item, int Count)> Takes = new();
    private static readonly Dictionary<uint, BuffTag> Cleanses = new();
    private static readonly Dictionary<string, (uint Node, string Talent)> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static IDisposable? _signals, _gates;
    private static volatile bool _revives;  // a program signals revives (EffectBlock.Revives)
    private static readonly Dictionary<uint, (ulong Step, EntityId Who)> Revivers = new();  // by impact id: the caster signalled before its revives

    /// <summary>Registers an ability, in place of what the same block made before: a data file's block has no mod to take it away at a reload.</summary>
    public static AbilityHandle Register(AbilityDefinition d)
    {
        lock (Gate)
        {
            if (Handles.Remove(d.Id, out var old)) old.Dispose();
            return Handles[d.Id] = Abilities.Register(d);
        }
    }

    internal static AbilityHandle? Find(string id)
    {
        lock (Gate) return Handles.GetValueOrDefault(id);
    }

    /// <summary>UI-generated abilities only: an old UI lifetime must not remove a newer registration.</summary>
    internal static void Remove(string id, AbilityHandle expected)
    {
        lock (Gate)
        {
            if (!Handles.TryGetValue(id, out var current) || !ReferenceEquals(current, expected)) return;
            Handles.Remove(id);
            if (ReferenceEquals(AbilityRegistry.Get(id), expected.Definition)) expected.Dispose();
        }
    }

    /// <summary>The id an ability is registered under.</summary>
    public static string IdOf(BlockContext ctx, AbilityRef r, string path)
    {
        if (string.IsNullOrWhiteSpace(r.Value)) throw new BlockError(ctx.Block, path, "this needs an ability: a block's name, or \"other-mod:name\"");
        var handle = ctx.Find(r.Value, path);
        if (handle is BlockHandle<AbilityBlock> ability) return ability.GameName;
        if (handle != null) throw new BlockError(ctx.Block, path, $"\"{r.Value}\" is a {handle.BlockType.Name.Replace("Block", "").ToLowerInvariant()}, not an ability");
        var own = ctx.Mod.Handles.Where(x => x.Value is BlockHandle<AbilityBlock>).Select(x => x.Key).Order();
        throw new BlockError(ctx.Block, path, $"no ability \"{r.Value}\" in this mod; define it first, or say \"other-mod:{r.Value}\"; there are: {string.Join(", ", own)}");
    }

    /// <summary>The tag a program signals, with the entity that casts as its value.</summary>
    public static uint CastTag(BlockContext ctx, AbilityRef r, (string Item, int Took, int More)? from, string path)
    {
        var id = IdOf(ctx, r, path);
        var cast = new Cast(id, from?.Item, from?.Took ?? 0, from?.More ?? 0);
        var low = BlockIds.Fnv($"{id}|{cast.Item}|{cast.Took}|{cast.More}") & 0x7FFF;
        lock (Gate)
            for (;; low = (low + 1) & 0x7FFF)
            {
                var tag = CastBit | low;
                if (Casts.TryGetValue(tag, out var have) && have != cast) continue;
                Casts[tag] = cast;
                return tag;
            }
    }

    /// <summary>The tag a program signals, with the entity that loses them as its value.</summary>
    public static uint TakeTag(string item, int count)
    {
        var low = BlockIds.Fnv($"{item}|{count}") & 0x7FFF;
        lock (Gate)
            for (;; low = (low + 1) & 0x7FFF)
            {
                var tag = TakeBit | low;
                if (Takes.TryGetValue(tag, out var have) && have != (item, count)) continue;
                Takes[tag] = (item, count);
                return tag;
            }
    }

    /// <summary>The tag a program signals, with the entity to cleanse of every debuff with <paramref name="tag"/> as its value
    /// (<see cref="EffectBlock.Cleanses"/>).</summary>
    public static uint CleanseTag(BuffTag tag)
    {
        var low = BlockIds.Fnv($"cleanse|{tag.Name}") & 0x7FFF;
        lock (Gate)
            for (;; low = (low + 1) & 0x7FFF)
            {
                var t = CleanseBit | low;
                if (Cleanses.TryGetValue(t, out var have) && have != tag) continue;
                Cleanses[t] = tag;
                return t;
            }
    }

    /// <summary>The tag a program signals, with the downed player to revive as its value (<see cref="EffectBlock.Revives"/>):
    /// the health share in thousandths, 1..1000. Since 0.2.0-dev.33.23.</summary>
    public static uint ReviveTag(double share)
    {
        _revives = true;
        return SignalTags.Revive | (uint)Math.Clamp(Math.Round(share * 1000), 1, 1000);
    }

    /// <summary>The tag a program signals, with its caster as its value, before its revives in the same step: the revive space with
    /// no share. A signal carries no root that lasts: the server reads the root a step later from the program's entity, which a
    /// one-shot delivery (an around, a cone) has destroyed by then (lab 12-20: the spell's revive named no reviver).</summary>
    public static uint ReviverTag => SignalTags.Revive;

    /// <summary>The health share a revive tag carries; null for a tag of another space.</summary>
    public static float? ReviveShareOf(uint tag) =>
        (tag & 0xFFFF8000) != SignalTags.Revive || (tag & 0x7FFF) is 0 or > 1000 ? null : (tag & 0x7FFF) / 1000f;

    /// <summary>Only those with this node of the game's tree can cast it.</summary>
    public static void GateOn(string ability, uint node, string talent)
    {
        lock (Gate) Gates[ability] = (node, talent);
    }

    // From the service's own tick, so that the subscriptions are the service's: a mod's would end with the mod.
    public static void Subscribe()
    {
        lock (Gate)
        {
            if (Casts.Count > 0 || Takes.Count > 0 || Cleanses.Count > 0 || _revives) _signals ??= Events.On<ImpactSignalEvent>(OnSignal);
            if (Gates.Count > 0) _gates ??= Events.On<AbilityCastEvent>(OnCast);
        }
    }

    internal static void OnSignal(ImpactSignalEvent e)  // internal: tests send signals
    {
        if (e.Tag == ReviverTag)
        {
            lock (Gate)
            {
                Revivers[e.Impact.ImpactId] = (e.Step, e.AsEntity);
                if (Revivers.Count > 64)
                    foreach (var k in Revivers.Where(kv => kv.Value.Step + 4 < e.Step).Select(kv => kv.Key).ToList()) Revivers.Remove(k);
            }
            return;
        }
        if (ReviveShareOf(e.Tag) is { } share)
        {
            Revive(e.AsEntity, share, ReviverOf(e));
            return;
        }
        Cast? cast;
        (string Item, int Count) take;
        BuffTag cleanse;
        lock (Gate)
        {
            if (!Casts.TryGetValue(e.Tag, out cast)) cast = null;
            if (!Takes.TryGetValue(e.Tag, out take)) take = default;
            if (!Cleanses.TryGetValue(e.Tag, out cleanse)) cleanse = default;
        }
        var who = e.AsEntity;
        if (who.IsNone) return;
        try
        {
            if (!cleanse.IsNone)
            {
                _ = Abilities.RemoveBuffsTagged(who, cleanse);
                return;
            }
            if (take.Item != null)
            {
                _ = Kiln.Items.Take(who, new ItemId(Content.Items.Get(take.Item)!.Id), take.Count);
                return;
            }
            if (cast == null) return;
            var result = Abilities.Cast(who, cast.Ability);
            if (cast.Item == null) return;
            if (!result.Ok)
            {
                if (cast.Took > 0) _ = Kiln.Items.Give(who, cast.Item, cast.Took);
                BlocksBridge.Log(LogLevel.Info, $"blocks: {cast.Ability} from {cast.Item} is refused for {who}: {result.Reason}");
            }
            else if (cast.More > 0) _ = Kiln.Items.Take(who, new ItemId(Content.Items.Get(cast.Item)!.Id), cast.More);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException or NullReferenceException or KilnUnavailableException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: a signal of a program did not go through ({who}): {ex.Message}");
        }
    }

    /// <summary>Who a program's revive is credited to: the caster it signalled in the same step (<see cref="ReviverTag"/>), else its
    /// root (none when the program's entity was gone when the signal was read).</summary>
    private static EntityId ReviverOf(ImpactSignalEvent e)
    {
        lock (Gate)
            return Revivers.TryGetValue(e.Impact.ImpactId, out var by) && by.Step == e.Step && !by.Who.IsNone ? by.Who : e.Impact.Root;
    }

    // A revive from a program (since 0.2.0-dev.33.23): Players.Revive, credited to the program's caster. It answers for
    // itself: a player who is not downed (any living friend in the area) is a result, not an error.
    private static void Revive(EntityId who, float share, EntityId reviver)
    {
        if (who.IsNone) return;
        try
        {
            var by = reviver == who ? EntityId.None : reviver;
            if (ReviveOverride is { } stand) stand(who, share, by);
            else _ = Players.Revive(who, share, by);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: a revive of a program did not go through ({who}): {ex.Message}");
        }
    }

    /// <summary>Tests: Players.Revive's stand-in (who, health share, reviver).</summary>
    internal static Action<EntityId, float, EntityId>? ReviveOverride;

    private static void OnCast(AbilityCastEvent e)
    {
        (uint Node, string Talent) gate;
        lock (Gate)
            if (!Gates.TryGetValue(e.Cast.Ability.Id, out gate)) return;
        if (GameTree.Query(e.Cast.Caster, gate.Node)?.Unlocked == true) return;
        e.Reason = $"needs the talent {gate.Talent}";
        e.Cancel();
    }
}
