// SPDX-License-Identifier: MIT
// Fishing (kiln.fishing, native/core/abi/services/kiln_fishing.h; docs/kiln/services/fishing.md). The game hands out one
// item per catch, a number fixed in its code; kiln-items hooks that one handout, lazily, and asks the rules and the
// subscribers here how many it is. Server world only: a dedicated server, or the game of the player who hosts.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What a catch is, as the game tells its catch templates apart. Since 1.0.0.</summary>
public enum FishingCatch
{
    /// <summary>A catch Kiln cannot place in one of the kinds below (another mod's catch template, for one).</summary>
    Other = 0,
    /// <summary>A fish.</summary>
    Fish = 1,
    /// <summary>A boot.</summary>
    Boot = 2,
    /// <summary>A treasure or junk catch.</summary>
    Treasure = 3,
}

/// <summary>The catches a <see cref="FishingRule"/> is for. Since 1.0.0.</summary>
[Flags]
public enum FishingCatches
{
    /// <summary>No catch. A rule needs at least one.</summary>
    None = 0,
    /// <summary>Fish.</summary>
    Fish = 1,
    /// <summary>Boots.</summary>
    Boot = 2,
    /// <summary>Treasure and junk.</summary>
    Treasure = 4,
    /// <summary>Catches of no kind Kiln knows.</summary>
    Other = 8,
    /// <summary>Every catch.</summary>
    All = Fish | Boot | Treasure | Other,
}

/// <summary>How many items a catch hands out. Several rules (and mods) stack: each factor multiplies and each
/// <see cref="Add"/> adds to the game's one item, on top of the <c>fishing.catchCountFactor</c> registry value; a rule with a
/// <see cref="Count"/> sets the number instead. Since 1.0.0.</summary>
/// <param name="Factor">Multiplies the count: 3 is three fish per catch. 0 or more.</param>
/// <param name="Catches">Which catches: fish only unless said otherwise.</param>
/// <param name="Add">Added after the factor; may be negative. A catch never goes below 0 items.</param>
/// <param name="Count">The count itself, whatever the factors say. Null: <paramref name="Factor"/> and <paramref name="Add"/> decide.</param>
/// <param name="Player">Only this player's catches. None: every player's.</param>
/// <param name="Item">Only catches of this item. None: every item.</param>
public sealed record FishingRule(double Factor = 1, FishingCatches Catches = FishingCatches.Fish, int Add = 0, int? Count = null,
    EntityId Player = default, ItemId Item = default);

/// <summary>A catch rule that is set. Dispose it to take the rule away; it goes by itself when the mod unloads. Since 1.0.0.</summary>
public sealed class FishingCatchRule : IDisposable
{
    internal FishingCatchRule(FishingRule rule, ulong handle, ModContext? mod, ulong owner)
    {
        Rule = rule;
        Handle = handle;
        Mod = mod;
        Owner = owner;
    }

    /// <summary>What the rule does.</summary>
    public FishingRule Rule { get; }
    internal ulong Handle { get; }
    internal ModContext? Mod { get; }
    internal ulong Owner { get; }
    internal bool Gone { get; set; }
    /// <summary>It was set with no mod on the thread (the rest of an await), so it may be taken away from the same place.</summary>
    internal bool SetOffMod { get; set; }
    internal Action? Detach { get; set; }

    /// <summary>Takes the rule away. The mod that set it does this, on the tick thread; another mod's call throws.</summary>
    /// <exception cref="InvalidOperationException">Another mod set this rule, or the call is not on the tick thread.</exception>
    [ServerOnly, TickThreadOnly]
    public void Dispose() => Fishing.Remove(this, fromOwner: true);
}

/// <summary>One rule in effect, of any mod. Since 1.0.0.</summary>
/// <param name="Rule">What it does.</param>
/// <param name="ModId">Whose it is; "kiln" when no loaded mod's.</param>
public sealed record FishingRuleInfo(FishingRule Rule, string ModId);

/// <summary>A player's catch is about to be handed out: change <see cref="Count"/>, or cancel so that nothing is handed out.
/// Posted on the tick thread of the server world, after the <c>fishing.catchCountFactor</c> registry value and every
/// <see cref="FishingRule"/>. Since 1.0.0.</summary>
/// <remarks>While someone subscribes, the game holds the catch for one step so the handlers can run on the tick thread. What is
/// gathered on land (crops, trees, rocks, the ground, broken things) is <see cref="Gathering.OnReward"/>'s.</remarks>
/// <example><code>
/// Events.On&lt;FishCaughtEvent&gt;(e =>
/// {
///     if (e.Kind == FishingCatch.Fish)
///         e.Count *= 3;   // boots and treasure stay as they are
/// });
/// </code></example>
[ServerOnly]
public sealed class FishCaughtEvent : CancelableEvent, IEntityEvent
{
    // Kiln runs this when a handler subscribes (Events.StartProducers): from then on a service tick registers or ends the
    // native listener as subscribers come and go.
    static FishCaughtEvent() => Fishing.StartEvents();

    internal FishCaughtEvent(EntityId player, ItemId item, FishingCatch kind, Guid spawnTable, int baseCount, int count)
    {
        Player = player;
        Item = item;
        Kind = kind;
        SpawnTable = spawnTable;
        BaseCount = baseCount;
        Count = count;
    }

    /// <summary>Who caught it.</summary>
    public EntityId Player { get; }

    /// <summary>The item caught.</summary>
    public ItemId Item { get; }

    /// <summary>The item's name for players, as <see cref="ItemInfo.DisplayName"/> gives it. Never null or empty.</summary>
    public string DisplayName => ItemNames.Of(Item).Name;

    /// <summary>A fish, a boot, or treasure.</summary>
    public FishingCatch Kind { get; }

    /// <summary>The spawn table the catch was rolled from (the <c>game:table_*</c> entries of the <c>fishing</c> registry are
    /// these tables); empty when the game did not say.</summary>
    public Guid SpawnTable { get; }

    /// <summary>The game's own count: 1.</summary>
    public int BaseCount { get; }

    /// <summary>How many the player gets: the registry value and the rules applied, then yours. 0 hands out nothing; below 0
    /// counts as 0. No upper limit of Kiln's own: more than fits the player's inventory makes the game take the catch back.</summary>
    public int Count { get; set; }

    bool IEntityEvent.Involves(EntityId entity) => entity == Player;

    /// <summary>The player, the count, the item and the kind, for logs.</summary>
    public override string ToString() => $"{Player} caught {Count} x {DisplayName} ({Item}), {Kind}";
}

/// <summary>How many items a catch gives. The game always hands out one; a rule or a <see cref="FishCaughtEvent"/> handler
/// changes that. Bite waits, attempts, spots and spawn tables are data: the <c>fishing</c> registry. Server world only
/// (a dedicated server, or the game of the player who hosts); players need no mod. Since 1.0.0.</summary>
/// <example><code>
/// // three fish per catch; boots and treasure stay one
/// Fishing.SetCatchRule(new FishingRule(Factor: 3, Catches: FishingCatches.Fish));
/// </code></example>
public static unsafe class Fishing
{
    internal const string Capability = "fishing.catch_count";

    private static readonly object Gate = new();
    private static readonly Dictionary<ulong, FishingCatchRule> Rules = new();  // by the native handle; under Gate
    private static IDisposable? _watch;
    private static ulong _subscription;
    private static bool _failed;

    /// <summary>The table (tests set it). Null: kiln.fishing is not here.</summary>
    internal static IFishingTable? Table;
    private static bool _looked;
    /// <summary>Whether the capability row is on (tests set it).</summary>
    internal static Func<bool> CapabilityOn = () => Capabilities.Is(Capability);
    /// <summary>How the subscription gets its tick (tests set it).</summary>
    internal static Func<string, Action<ulong>, IDisposable?> AddTick = (name, step) => ServiceTickAccess.Add(name, step);

    /// <summary>True when catch rules and <see cref="FishCaughtEvent"/> work here: kiln.items found the game's catch handout
    /// on this build, can tell fish from boots and treasure there (capability <c>fishing.catch_count</c> says why not) and has
    /// not turned it off. Read live.</summary>
    public static bool Available => Capabilities.Is("fishing.catch_count") && Current is { } t && t.Available();

    /// <summary>Sets a rule for how many items a catch gives. It is the calling mod's, stacks with every other rule and stays
    /// until disposed or the mod unloads.</summary>
    /// <exception cref="ArgumentException">The factor is negative or not finite, the count is negative, or
    /// <see cref="FishingRule.Catches"/> names no catch.</exception>
    /// <exception cref="KilnUnavailableException"><c>fishing.catch_count</c> is off here.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("fishing.catch_count")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static FishingCatchRule SetCatchRule(FishingRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!ModContext.TryCallerOrRetired("Fishing.SetCatchRule", System.Reflection.Assembly.GetCallingAssembly(), out var mod))
            return new FishingCatchRule(rule, 0, null, 0) { Gone = true };  // a gone mod's late call: nothing is set
        Services.RequireTickThread("Fishing.SetCatchRule");
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        if (!double.IsFinite(rule.Factor) || rule.Factor < 0 || rule.Factor > float.MaxValue)
            throw new ArgumentException($"a catch factor is 0 or more, not {rule.Factor}", nameof(rule));
        if (rule.Count is < 0) throw new ArgumentException($"a catch count is 0 or more, not {rule.Count}", nameof(rule));
        if (rule.Catches == FishingCatches.None || (rule.Catches & ~FishingCatches.All) != 0)
            throw new ArgumentException($"a rule is for one or more of FishingCatches, not {(int)rule.Catches}", nameof(rule));
        var table = Require("Fishing.SetCatchRule");
        if (mod is not null && ModContext.LateCall("Fishing.SetCatchRule", mod))
            return new FishingCatchRule(rule, 0, null, 0) { Gone = true };  // the retired instance's own call: nothing is set
        var owner = mod?.Owner ?? 0;
        var native = new FishingNative.Rule
        {
            Size = (uint)sizeof(FishingNative.Rule), KindMask = (uint)rule.Catches, Player = rule.Player.Value, ItemId = rule.Item.Value,
            Factor = (float)rule.Factor, FlatAdd = rule.Add, OverrideCount = rule.Count ?? -1,
        };
        var rc = table.SetRule(owner, in native, out var handle);
        if (rc == ItemsNative.WrongThread) throw new InvalidOperationException("Fishing.SetCatchRule must be called on the tick thread");
        if (rc != ItemsNative.Ok) throw ServiceCaps.Unavailable(Capability, $"Fishing.SetCatchRule: kiln.fishing refused the rule ({rc}); see kiln.log");
        var set = new FishingCatchRule(rule, handle, mod, owner);
        if (ModContext.FiledAsKilns(mod)) set.SetOffMod = true;
        lock (Gate) Rules[handle] = set;
        if (mod != null)
        {
            Action retire = () => Remove(set, fromOwner: false);
            if (mod.TryOnRetiring(retire)) set.Detach = () => mod.Retiring -= retire;
            else Remove(set, fromOwner: false);  // it unloaded meanwhile
        }
        return set;
    }

    /// <summary>Every catch rule in effect, of every mod. Any thread.</summary>
    /// <exception cref="KilnUnavailableException">kiln.fishing is not here (another side, or an older Kiln).</exception>
    [ServerOnly, AnyThread]
    public static IReadOnlyList<FishingRuleInfo> CatchRules()
    {
        var table = Current ?? throw ServiceCaps.Unavailable(Capability, "Fishing.CatchRules: kiln.fishing is not here");
        var entries = table.ListRules();
        var mods = new ItemsReceived.ModNames();
        return entries.Select(e => new FishingRuleInfo(
            new FishingRule(e.Rule.Factor, (FishingCatches)e.Rule.KindMask, e.Rule.FlatAdd, e.Rule.OverrideCount < 0 ? null : e.Rule.OverrideCount,
                new EntityId(e.Rule.Player), new ItemId(e.Rule.ItemId)),
            mods.Of(e.Owner))).ToArray();
    }

    internal static void Remove(FishingCatchRule rule, bool fromOwner)
    {
        if (fromOwner)
        {
            if (!ModContext.TryCaller("FishingCatchRule.Dispose", out var caller)) return;  // late: the revoke took the rule
            Services.RequireTickThread("FishingCatchRule.Dispose");
            if (!ReferenceEquals(caller, rule.Mod) && !(caller is null && rule.SetOffMod))
                throw new InvalidOperationException("this catch rule is another mod's: the mod that set it takes it away");
        }
        if (rule.Gone) return;
        rule.Gone = true;
        rule.Detach?.Invoke();
        lock (Gate) Rules.Remove(rule.Handle);
        Current?.RemoveRule(rule.Handle);  // not found: the native side took it when the owner went
    }

    internal static IFishingTable? Current
    {
        get
        {
            if (Table != null || _looked) return Table;
            _looked = true;
            var t = Services.Get<FishingNative.Api>(FishingNative.Service, FishingNative.Version);
            if (t != null && t->Header.Size >= (uint)sizeof(FishingNative.Api)) Table = new NativeTable(t);
            return Table;
        }
    }

    /// <summary>The <c>fishing.catchCountFactor</c> kiln.fishing holds for a catch template (1: none), null when it does not
    /// answer. Kiln's own build proof reads it; mods read the registry.</summary>
    internal static float? RegistryFactor(Guid template)
    {
        var t = Services.Get<FishingNative.Api>(FishingNative.Service, FishingNative.Version);
        if (t == null || t->Header.Size < (uint)sizeof(FishingNative.Api)) return null;
        var guid = stackalloc byte[16];
        template.TryWriteBytes(new Span<byte>(guid, 16));
        float factor = 1;
        uint held = 0;
        if (t->GetRegistryFactor(guid, &factor, &held) != 0) return null;
        return held != 0 ? factor : 1f;
    }

    private static IFishingTable Require(string api)
    {
        if (!CapabilityOn() || Current is not { } t) throw ServiceCaps.Unavailable(Capability, $"{api}: the catch count is not available here");
        return t;
    }

    /// <summary>For tests: forget the table, the rules and the subscription.</summary>
    internal static void Reset()
    {
        Table = null;
        _looked = false;
        lock (Gate) Rules.Clear();
        _watch?.Dispose();
        _watch = null;
        _subscription = 0;
        _failed = false;
    }

    internal static void StartEvents() => _watch ??= AddTick("kiln.items fishing", Sync);

    internal static void Sync(ulong step)
    {
        var want = Events.HasSubscribers<FishCaughtEvent>();
        if (want == (_subscription != 0) || (want && _failed)) return;
        if (Current is not { } t) return;
        if (want)
        {
            var rc = t.Subscribe(&OnCatch, out var handle);
            if (rc == ItemsNative.Ok) _subscription = handle;
            else
            {
                _failed = true;  // not retried until a restart: the build has no hook, or it was turned off
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.items: FishCaughtEvent is off (kiln.fishing answered {rc}; see kiln.log)");
            }
        }
        else
        {
            t.Unsubscribe(_subscription);
            _subscription = 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnCatch(FishingNative.CatchEvent* ev, void* user)
    {
        try
        {
            Handle(ref *ev);
        }
        catch
        {
            // never let an exception cross into native code
        }
    }

    /// <summary>Posts the event for one catch and writes the handlers' verdict back.</summary>
    internal static void Handle(ref FishingNative.CatchEvent ev)
    {
        if (!Events.HasSubscribers<FishCaughtEvent>()) return;
        Guid table;
        fixed (byte* p = ev.SpawnTableGuid) table = new Guid(new ReadOnlySpan<byte>(p, 16));
        var posted = new FishCaughtEvent(new EntityId(ev.Player), new ItemId(ev.ItemId),
            ev.CatchKind <= (uint)FishingCatch.Treasure ? (FishingCatch)ev.CatchKind : FishingCatch.Other, table,
            (int)Math.Min(ev.BaseCount, int.MaxValue), (int)Math.Min(ev.Count, int.MaxValue)) { Canceled = ev.Canceled != 0 };
        Events.Post(posted);
        ev.Count = (uint)Math.Max(0, posted.Count);
        ev.Canceled = posted.Canceled ? 1u : 0u;
    }

    /// <summary>What the managed side asks of kiln.fishing: the native table in a game, a made-up one in tests.</summary>
    internal interface IFishingTable
    {
        bool Available();
        int SetRule(ulong owner, in FishingNative.Rule rule, out ulong handle);
        int RemoveRule(ulong handle);
        IReadOnlyList<FishingNative.RuleEntry> ListRules();
        int Subscribe(delegate* unmanaged[Cdecl]<FishingNative.CatchEvent*, void*, void> fn, out ulong handle);
        int Unsubscribe(ulong handle);
    }

    private sealed class NativeTable(FishingNative.Api* api) : IFishingTable
    {
        private readonly FishingNative.Api* _api = api;

        public bool Available() => _api->Available() != 0;

        public int SetRule(ulong owner, in FishingNative.Rule rule, out ulong handle)
        {
            ulong h = 0;
            var copy = rule;
            var rc = _api->SetRule(owner, &copy, &h);
            handle = h;
            return rc;
        }

        public int RemoveRule(ulong handle) => _api->RemoveRule(handle);

        public IReadOnlyList<FishingNative.RuleEntry> ListRules()
        {
            uint count = 0;
            if (_api->ListRules(null, 0, &count) != ItemsNative.Ok || count == 0) return [];
            var buffer = new FishingNative.RuleEntry[count + 8];  // room for rules set since the count
            uint now = 0;
            fixed (FishingNative.RuleEntry* p = buffer)
                if (_api->ListRules(p, (uint)buffer.Length, &now) != ItemsNative.Ok) return [];
            return buffer.AsSpan(0, (int)Math.Min(now, (uint)buffer.Length)).ToArray();
        }

        public int Subscribe(delegate* unmanaged[Cdecl]<FishingNative.CatchEvent*, void*, void> fn, out ulong handle)
        {
            ulong h = 0;
            var rc = _api->SubscribeCatch(0UL, fn, null, &h);
            handle = h;
            return rc;
        }

        public int Unsubscribe(ulong handle) => _api->UnsubscribeCatch(handle);
    }
}

/// <summary>kiln.fishing v1's records and table (native/core/abi/services/kiln_fishing.h).</summary>
internal static unsafe class FishingNative
{
    public const string Service = "kiln.fishing";
    public const uint Version = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct Rule  // 32 bytes
    {
        public uint Size, KindMask, Player, ItemId;
        public float Factor;
        public int FlatAdd, OverrideCount;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RuleEntry  // 56 bytes
    {
        public uint Size, Reserved;
        public ulong Handle, Owner;
        public Rule Rule;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CatchEvent  // 48 bytes
    {
        public uint Size, CatchKind, Player, ItemId, BaseCount, Count, Canceled, Reserved;
        public fixed byte SpawnTableGuid[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Api
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint> Available;
        public delegate* unmanaged[Cdecl]<ulong, Rule*, ulong*, int> SetRule;
        public delegate* unmanaged[Cdecl]<ulong, int> RemoveRule;
        public delegate* unmanaged[Cdecl]<ulong, int> ClearOwner;
        public delegate* unmanaged[Cdecl]<ulong, Rule*, int> GetRule;
        public delegate* unmanaged[Cdecl]<RuleEntry*, uint, uint*, int> ListRules;
        public delegate* unmanaged[Cdecl]<byte*, float, ulong, int> SetRegistryFactor;
        public delegate* unmanaged[Cdecl]<byte*, float*, uint*, int> GetRegistryFactor;
        public delegate* unmanaged[Cdecl]<byte*, uint, int> RegisterCatchTemplate;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<CatchEvent*, void*, void>, void*, ulong*, int> SubscribeCatch;
        public delegate* unmanaged[Cdecl]<ulong, int> UnsubscribeCatch;
        public delegate* unmanaged[Cdecl]<void*, int> Status;
    }
}
