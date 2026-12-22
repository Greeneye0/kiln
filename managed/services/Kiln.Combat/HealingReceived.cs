// SPDX-License-Identifier: MIT
// healing-received: a share added to the heals an entity receives (since 0.2.0-dev.32.37). The game has no such attribute
// (its HealingMod is the healer's: applyDamage reads it from the attacker's components), so Kiln makes one: the mod attribute
// "kiln:healing-received" (ModAttributes.cs), which statuses, perks, talents, affixes and armour grant through the game's own
// apply and revert, as they grant the game's attributes. Kiln applies it in the heal event path: while it is defined or any
// share is registered, kiln.combat's own EntityHealEvent handler scales the amount, before every mod's handler.
using System.Runtime.CompilerServices;
using System.Reflection;
namespace Kiln;

public static partial class Combat
{
    /// <summary>Changes the healing <paramref name="entity"/> receives by <paramref name="share"/>: 0.25 is a quarter more,
    /// -0.5 half, -1 none. Every share on the entity is added up (this mod's, other mods', and Kiln's healing-received
    /// attribute, <see cref="Attributes.HealingReceived"/>, which statuses, perks, talents, affixes and armour grant), and the
    /// heal is multiplied by 1 + their sum, never below 0 (<see cref="HealingReceivedOf"/>). It applies to healing hits
    /// (spells), effects that add health (potions, food, skills) and <see cref="Heal"/>; natural regeneration has its own stat
    /// (<c>Stat.HealthRegen</c>, the game's HealthRechargeMod) and is left alone. Kiln scales
    /// <see cref="PendingHitEvent.Amount"/> in an <see cref="EntityHealEvent"/> handler of its own that runs before every
    /// mod's handler (also their <see cref="EventPriority.Highest"/> ones), so every mod handler sees the scaled amount
    /// (<see cref="PendingHitEvent.OriginalAmount"/> keeps the heal as it came) and can still change it. The share holds until
    /// it is disposed or its mod unloads. A mod that has unloaded adds no share (since 1.0). Tick thread, server. Since
    /// 0.2.0-dev.32.37.</summary>
    /// <remarks>While any share is registered, or Kiln's healing-received attribute is defined, Kiln subscribes to
    /// <see cref="EntityHealEvent"/>, which holds every entity hit for one step (about 41 ms on a dedicated server), as any
    /// heal or hurt handler does.</remarks>
    /// <example><code>
    /// using var blessed = Combat.AddHealingReceived(player.Entity, 0.5);   // heals on this player are 50% stronger
    /// </code></example>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is none, or <paramref name="share"/> is not a finite
    /// number.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable AddHealingReceived(EntityId entity, double share)
    {
        Game.AssertTickThread();
        if (entity.IsNone) throw new ArgumentException("no entity", nameof(entity));
        if (!double.IsFinite(share)) throw new ArgumentException($"{share} is not a number", nameof(share));
        const string api = "Combat.AddHealingReceived";
        if (!ModContext.TryCallerOrRetired(api, Assembly.GetCallingAssembly(), out var mod) || ModContext.LateCall(api, mod))
            return InertHandle.Instance;
        return HealingReceivedRuntime.Add(entity, share, mod);
    }

    /// <summary>The multiplier the heals <paramref name="entity"/> receives get now: 1 + the sum of its healing-received
    /// shares (<see cref="AddHealingReceived"/>, <c>Abilities.AddHealingReceivedWhile</c> and the value of
    /// <see cref="Attributes.HealingReceived"/>), never below 0. 1 when it has none. Tick thread, server. Since
    /// 0.2.0-dev.32.37.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static double HealingReceivedOf(EntityId entity) => HealingReceivedRuntime.Multiplier(entity);
}

public static partial class Attributes
{
    /// <summary>Kiln's own attribute for the healing an entity receives, <c>"kiln:healing-received"</c> (display name
    /// "Healing Received", <see cref="AttributeFormat.Share"/>: 0.25 is a quarter more, -0.5 half; at least -1). The game has
    /// none (its HealingMod, <c>Stat.Healing</c>, is the healer's), so Kiln defines it as a mod attribute: a status, perk,
    /// talent or affix grants it with <c>Stat.HealingReceived</c> (JSON <c>"healing-received"</c>), armour with
    /// <c>EquipBonus.Of(Attributes.HealingReceived)</c>, code with <see cref="ModAttribute.Add"/>, and it adds up with
    /// <see cref="Combat.AddHealingReceived"/>'s shares (<see cref="Combat.HealingReceivedOf"/>). It is defined the first time
    /// anything names it (this property, <c>Stat.HealingReceived</c>, a data file's <c>"healing-received"</c>); from then on
    /// Kiln scales heals by it. Needs <c>combat.mod_attributes</c> for the game's grants to reach it. Since 0.2.0-dev.32.37.
    /// Since 0.2.0-dev.32.38 Kiln hides this shared attribute in the Backpack's Attributes (mods) panel even while a bonus
    /// is active. Item tooltips still show the bonus.</summary>
    public static ModAttribute HealingReceived => HealingReceivedRuntime.Define();
}

/// <summary>The healing-received shares, Kiln's attribute and the heal handler that applies them.</summary>
internal static class HealingReceivedRuntime
{
    private sealed class Share(EntityId entity, double value, ModContext? owner) : IDisposable
    {
        public readonly EntityId Entity = entity;
        public readonly double Value = value;
        public readonly ModContext? Owner = owner;
        public Action? OnRetire;
        public void Dispose() => Remove(this);
    }

    private sealed class Provider(Func<EntityId, double> sum) : IDisposable
    {
        public readonly Func<EntityId, double> Sum = sum;
        public void Dispose() => RemoveProvider(this);
    }

    /// <summary>The attribute's name and key (<c>"kiln:healing-received"</c>): its ids come from the key alone.</summary>
    internal const string Name = "healing-received", Key = "kiln:" + Name;

    /// <summary>The largest heal a scale gives (a heal already larger keeps its amount): far above any health, and adding it
    /// to a health never overflows a 32-bit number.</summary>
    internal const int MaxHeal = 1_000_000_000;

    private static readonly object Gate = new();
    private static readonly List<Share> Shares = new();
    private static readonly List<Provider> Providers = new();
    private static ModAttribute? _attribute;
    private static IDisposable? _sub;

    /// <summary>Tests: the subscription is made (false keeps the seams pure).</summary>
    internal static bool Subscribes = true;

    /// <summary>Tests: the attribute's value of an entity (null: the attribute's own <see cref="ModAttribute.Get(EntityId)"/>).</summary>
    internal static Func<EntityId, double>? AttributeOverride;

    /// <summary>Kiln's attribute, defined on first use (Kiln's, not the calling mod's: it never retires).</summary>
    internal static ModAttribute Define()
    {
        lock (Gate)
            if (_attribute is { } have) return have;
        ModAttribute a;
        var was = ModContext.CurrentMod;
        using var noModFlow = ModAttribution.WithoutModFlow();
        ModContext.CurrentMod = null;
        try
        {
            a = Attributes.Define(Name, new ModAttributeOptions
            {
                DisplayName = "Healing Received",
                Description = "Changes the heals you receive: +25% is a quarter more, -50% half. Natural regeneration is not a heal.",
                Format = AttributeFormat.Share,
                Shown = false,
                Min = -1,
            });
        }
        finally { ModContext.CurrentMod = was; }
        lock (Gate) _attribute ??= a;
        Sync();
        return a;
    }

    /// <summary>Tests with subscriptions disabled must drop the cached definition when resetting the registry.</summary>
    internal static void ResetDefinitionForTests()
    {
        lock (Gate) _attribute = null;
    }

    /// <summary>True once the attribute is defined.</summary>
    internal static bool Defined
    {
        get { lock (Gate) return _attribute is not null; }
    }

    internal static IDisposable Add(EntityId entity, double value, ModContext? owner)
    {
        var s = new Share(entity, value, owner);
        lock (Gate) Shares.Add(s);
        if (owner is not null && !owner.TryOnRetiring(s.OnRetire = () => Remove(s)))
        {
            Remove(s);
            return InertHandle.Instance;
        }
        Sync();
        return s;
    }

    /// <summary>A source of shares other services keep (Kiln.Abilities' "while it has this buff"): the sum it gives for an
    /// entity is added to the entity's own shares. Disposing it takes it away.</summary>
    internal static IDisposable AddProvider(Func<EntityId, double> sum)
    {
        var p = new Provider(sum);
        lock (Gate) Providers.Add(p);
        Sync();
        return p;
    }

    private static void Remove(Share s)
    {
        lock (Gate)
            if (!Shares.Remove(s)) return;
        if (s.Owner is { } owner && s.OnRetire is { } retire) owner.Retiring -= retire;
        Sync();
    }

    private static void RemoveProvider(Provider p)
    {
        lock (Gate)
            if (!Providers.Remove(p)) return;
        Sync();
    }

    internal static int Count
    {
        get { lock (Gate) return Shares.Count + Providers.Count; }
    }

    /// <summary>1 + every share of the entity and the attribute's value, never below 0 (1 when the sum is no number: two
    /// shares so large they overflow either way).</summary>
    internal static double Multiplier(EntityId entity)
    {
        if (entity.IsNone) return 1;
        Share[] shares;
        Provider[] providers;
        ModAttribute? attribute;
        lock (Gate)
        {
            if (Shares.Count == 0 && Providers.Count == 0 && _attribute is null) return 1;
            shares = Shares.ToArray();
            providers = Providers.ToArray();
            attribute = _attribute;
        }
        var sum = 0.0;
        foreach (var s in shares)
            if (s.Entity == entity) sum += s.Value;
        foreach (var p in providers)
        {
            try { sum += p.Sum(entity); }
            catch (Exception x) when (x is InvalidOperationException or KilnUnavailableException or ArgumentException) { }
        }
        if (attribute is not null || AttributeOverride is not null)
        {
            try { sum += AttributeOverride is { } f ? f(entity) : attribute!.Get(entity); }
            catch (Exception x) when (x is InvalidOperationException or KilnUnavailableException or ArgumentException) { }
        }
        var m = 1 + sum;
        return double.IsNaN(m) ? 1 : Math.Max(0, m);
    }

    /// <summary>The amount a heal of <paramref name="amount"/> becomes under <paramref name="multiplier"/>: rounded half away
    /// from zero, never below 0, and at most <see cref="MaxHeal"/> (a heal already larger keeps its amount).</summary>
    internal static int Scale(int amount, double multiplier)
    {
        if (multiplier == 1 || amount <= 0 || double.IsNaN(multiplier)) return amount;
        var r = Math.Round(amount * multiplier, MidpointRounding.AwayFromZero);
        if (!(r > 0)) return 0;
        return r >= MaxHeal ? Math.Max(amount, MaxHeal) : (int)r;
    }

    /// <summary>Applies the entity's multiplier to a heal (not natural regeneration).</summary>
    internal static void Apply(EntityHealEvent e)
    {
        if (e.Canceled || e.Cause == HealCause.Regeneration) return;
        var m = Multiplier(e.Target);
        if (m != 1) e.Amount = Scale(e.Amount, m);
    }

    // Kiln's subscription, not the calling mod's: it would end with that mod. It runs before every mod's heal handler. The
    // attribute may be defined off the tick thread (a block compiling), so the subscription has a lock of its own.
    private static readonly object SubGate = new();

    private static void Sync()
    {
        if (!Subscribes) return;
        lock (SubGate)
        {
            bool want;
            lock (Gate) want = Shares.Count > 0 || Providers.Count > 0 || _attribute is not null;
            if (want && _sub is null)
            {
                var was = ModContext.CurrentMod;
                using var noModFlow = ModAttribution.WithoutModFlow();
                ModContext.CurrentMod = null;
                try { _sub = Events.OnBeforeMods<EntityHealEvent>(Apply); }
                finally { ModContext.CurrentMod = was; }
            }
            else if (!want && _sub is { } sub)
            {
                _sub = null;
                sub.Dispose();
            }
        }
    }
}
