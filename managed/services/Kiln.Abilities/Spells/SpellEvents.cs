// SPDX-License-Identifier: MIT
// SpellEvents (0.2.0-dev.32.37): the lifecycle of a staff spell as four synchronous, cancellable events. Start and ready come
// from kiln.combat.cast's link at the ranged weapon state machine; releases from Combat.OnRelease (a spell's projectile
// and fixed entities) and kiln.combat.cast's SpawnImpact link; impacts from kiln.abilities' native attachments
// (applyDamage, applyBuff, forEachCollisionInStream) inside the delivery's program; refunds through kiln.combat.cast's
// payment link. Evidence: docs/re/abilities.md section 18; guide docs/kiln/modding/spell-events.md.
using System.Reflection;
using System.Collections.Frozen;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>What <see cref="SpellEvents"/> can do on this build and what it has done (<see cref="SpellEvents.Status"/>). Since
/// 0.2.0-dev.32.37.</summary>
/// <param name="CastPhases">Start and ready (<see cref="SpellEvents.OnCastStart"/>, <see cref="SpellEvents.OnCastReady"/>):
/// kiln.combat.cast's state machine link resolved.</param>
/// <param name="ProjectileReleases">Releases of projectiles and entities (<c>Combat.OnRelease</c>).</param>
/// <param name="ImpactReleases">Releases of SpawnImpact events (kiln.combat.cast).</param>
/// <param name="Impacts">Impacts (kiln.abilities' native attachments).</param>
/// <param name="Refunds">A cancelled release's costs can be given back (<see cref="SpellCastEvent.Refund"/>; capability
/// <c>combat.cast_refund</c>, its payment link goes in with the first <see cref="SpellEvents.OnCast"/> handler).</param>
/// <param name="Detail">Why a part is off ("" when everything is on).</param>
/// <param name="Phases">Start and ready changes the game made while a handler listened.</param>
/// <param name="Canceled">Of them refused, held or aborted.</param>
/// <param name="ImpactReleaseCount">SpawnImpact releases seen.</param>
/// <param name="Faults">Handler calls that faulted natively (the game's decision stood).</param>
/// <param name="Refunded">Cancelled releases whose costs of the step were given back.</param>
/// <param name="PaymentsSkipped">The cost payments those refunds skipped (a cast pays mana and its charge separately).</param>
public sealed record SpellEventsStatus(bool CastPhases, bool ProjectileReleases, bool ImpactReleases, bool Impacts, bool Refunds,
    string Detail, ulong Phases, ulong Canceled, ulong ImpactReleaseCount, ulong Faults, ulong Refunded, ulong PaymentsSkipped);

/// <summary>
/// A staff spell's lifecycle as four cancellable events: <see cref="OnCastStart"/> (the charge begins),
/// <see cref="OnCastReady"/> (charged, the release follows), <see cref="OnCast"/> (each release: a projectile, a beam, an
/// entity at the cursor, a channel tick) and <see cref="OnImpact"/> (each hit, heal, buff or world touch of what it
/// delivered). Handlers run synchronously on the game's job threads, inside the server world's step, possibly on several at
/// once (each player's cast, each delivery's program): read and decide, keep shared state thread-safe, do not block, and
/// queue other work with <c>Context.Scheduler.Post</c>. Since 0.2.0-dev.32.37.
/// </summary>
/// <remarks>
/// <para>Staff spells only: a wand's bolt is the wand's own attack (no spell item) and raises none of these. A creature
/// raises <see cref="OnCast"/> when it releases with a spell item and <see cref="OnImpact"/> for its spell items' and its
/// Magic hits; creatures have no charge, so never start or ready.</para>
/// <para>Cost: nothing is hooked until the first handler of a kind; with none left, each link returns after one load. The
/// events are stack records: raising one allocates nothing (a blizzard's 90 impacts in 8 s are 90 calls, no garbage).</para>
/// </remarks>
/// <example>
/// <code>
/// // a 3 s cooldown per player, refused before anything is spent
/// var ready = new Dictionary&lt;EntityId, long&gt;();
/// SpellEvents.OnCastStart((ref SpellCastStartEvent e) =&gt;
/// {
///     lock (ready) { if (ready.TryGetValue(e.Caster, out var t) &amp;&amp; Environment.TickCount64 &lt; t) e.Cancel(); }
/// });
/// SpellEvents.OnCast((ref SpellCastEvent e) =&gt;
/// {
///     lock (ready) ready[e.Caster] = Environment.TickCount64 + 3000;
/// });
/// </code>
/// </example>
public static unsafe class SpellEvents
{
    // ------------------------------------------------------------------------------------------------ handlers --

    internal sealed class Entry<T> : IDisposable where T : Delegate
    {
        public required T Handler;
        public required int Priority;
        public required long Order;
        public required ModContext? Mod;
        public required Action<Entry<T>> Remove;
        public int Faults;
        /// <summary>An impact handler that sees each part of a creature it hits (<see cref="OnImpact"/>'s eachPart).</summary>
        public bool EachPart;
        public volatile bool Active = true;
        public void Dispose() => Remove(this);
    }

    internal sealed class HandlerList<T> where T : Delegate
    {
        public Entry<T>[] Items = [];
        public readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    }

    private static readonly object Gate = new();
    private static long _order;
    internal static readonly HandlerList<SpellCastStartHandler> Starts = new();
    internal static readonly HandlerList<SpellCastReadyHandler> Readies = new();
    internal static readonly HandlerList<SpellCastHandler> Casts = new();
    internal static readonly HandlerList<SpellImpactHandler> Impacts = new();

    /// <summary>Runs <paramref name="handler"/> when a staff spell begins to charge (see <see cref="SpellCastStartEvent"/>).
    /// Handlers run by <paramref name="priority"/>, highest first. Dispose the handle, or it ends when the mod unloads.</summary>
    /// <exception cref="KilnUnavailableException">The start and ready link is off on this build (<see cref="Status"/>
    /// says why).</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnCastStart(SpellCastStartHandler handler, int priority = 0) =>
        Add("SpellEvents.OnCastStart", Starts, handler, priority, EnsurePhases, CheckPhases, Assembly.GetCallingAssembly());

    /// <summary>Runs <paramref name="handler"/> when a staff spell is charged, before it is released (see
    /// <see cref="SpellCastReadyEvent"/>).</summary>
    /// <exception cref="KilnUnavailableException">The start and ready link is off on this build.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnCastReady(SpellCastReadyHandler handler, int priority = 0) =>
        Add("SpellEvents.OnCastReady", Readies, handler, priority, EnsurePhases, CheckPhases, Assembly.GetCallingAssembly());

    /// <summary>Runs <paramref name="handler"/> for each release of a spell, before anything is spawned (see
    /// <see cref="SpellCastEvent"/>). Spell handlers run after every <c>Combat.OnRelease</c> handler.</summary>
    /// <exception cref="KilnUnavailableException">Neither release link is on on this build.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnCast(SpellCastHandler handler, int priority = 0) =>
        Add("SpellEvents.OnCast", Casts, handler, priority, EnsureReleases, CheckReleases, Assembly.GetCallingAssembly());

    /// <summary>Runs <paramref name="handler"/> for each impact of a spell's delivery, before the game applies it (see
    /// <see cref="SpellImpactEvent"/>). A delivery that touches a creature and its weak spot (or another of its parts) in the
    /// same step is one impact on the creature (<see cref="SpellImpactEvent.Target"/>), with the part it touched first as
    /// <see cref="SpellImpactEvent.Part"/>: a heal or a stack per hit counts once. The game itself keeps one hit per creature
    /// and impact. Since 0.2.0-dev.32.37.</summary>
    /// <param name="handler">The handler.</param>
    /// <param name="priority">Handlers run highest first.</param>
    /// <param name="eachPart">Also run for the other parts' impacts of the same hit (each with its own <see cref="SpellImpactEvent.Part"/>,
    /// <see cref="SpellImpactEvent.IsRepeat"/> true): what the first impact's handlers decided stands for them (a cancelled hit stays
    /// cancelled on every part).</param>
    /// <exception cref="KilnUnavailableException">kiln.abilities' native attachments are off.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnImpact(SpellImpactHandler handler, int priority = 0, bool eachPart = false) =>
        Add("SpellEvents.OnImpact", Impacts, handler, priority, EnsureImpacts, CheckImpacts, Assembly.GetCallingAssembly(), eachPart);

    // A late call keeps nothing; the retired instance's own call gets the checks it had (check: the link refusal, without
    // setting anything), then nothing.
    private static IDisposable Add<T>(string api, HandlerList<T> list, T handler, int priority, Action ensure, Action check,
        Assembly calling, bool eachPart = false) where T : Delegate
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (!ModContext.TryCallerOrRetired(api, calling, out var mod, handler)) return NothingHandle.Instance;
        Services.RequireTickThread("SpellEvents");
        if (mod is { Alive: false })
            lock (Gate) check();
        if (ModContext.LateCall(api, mod)) return NothingHandle.Instance;
        lock (Gate)
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // what the links start is Kiln's
            ensure();
            if (mod != null && !list.Watched.Contains(mod))
            {
                if (!mod.TryOnRetiring(() => RemoveMod(list, mod)))
                {
                    ReleaseIdle();
                    return NothingHandle.Instance;
                }
                list.Watched.Add(mod);
            }
            var e = new Entry<T>
            {
                Handler = handler, Priority = priority, Order = Interlocked.Increment(ref _order), Mod = mod,
                Remove = x => Remove(list, x), EachPart = eachPart,
            };
            var next = new System.Collections.Generic.List<Entry<T>>(list.Items) { e };
            next.Sort((a, b) => a.Priority != b.Priority ? b.Priority.CompareTo(a.Priority) : a.Order.CompareTo(b.Order));
            Volatile.Write(ref list.Items, next.ToArray());
            EnsureTick();
            return e;
        }
    }

    private static void Remove<T>(HandlerList<T> list, Entry<T> e) where T : Delegate
    {
        e.Active = false;
        lock (Gate)
        {
            Volatile.Write(ref list.Items, list.Items.Where(x => !ReferenceEquals(x, e)).ToArray());
            ReleaseIdle();
        }
    }

    private static void RemoveMod<T>(HandlerList<T> list, ModContext mod) where T : Delegate
    {
        lock (Gate)
        {
            list.Watched.Remove(mod);
            foreach (var x in list.Items)
                if (ReferenceEquals(x.Mod, mod)) x.Active = false;
            Volatile.Write(ref list.Items, list.Items.Where(x => !ReferenceEquals(x.Mod, mod)).ToArray());
            ReleaseIdle();
        }
    }

    // ------------------------------------------------------------------------------------------- the links -----

    private static bool _phasesSet, _impactReleaseSet, _phasesWaiting, _impactReleaseWaiting;
    private static IDisposable? _onRelease;
    private static IDisposable[]? _attachments;
    private static string _phaseDetail = "", _releaseDetail = "", _impactDetail = "";

    // A joined client steps no server world, and a game client's main menu (a mod's OnLoad) and client world are not the
    // server world's thread, where kiln.combat.cast takes its links: there a subscription keeps its handler and the link
    // waits for a hosted server world's first step (ServerWorldLinks). What is off on this build still throws at once.
    private static bool JoinedClient => Client.Available && Client.IsRemote;
    private static bool LinksWait => JoinedClient || ServerWorldLinks.MustWait;

    private static void CheckPhases()
    {
        if (_phasesSet || _phasesWaiting) return;
        var t = SpellsNative.T;
        if (t == null || t->SetPhaseDispatcher == null) throw new KilnUnavailableException(SpellsNative.RowPhases, "SpellEvents: " + SpellsNative.Why());
    }

    private static void CheckReleases()
    {
        if (_impactReleaseSet || _impactReleaseWaiting || _onRelease != null) return;
        var t = SpellsNative.T;
        if ((t == null || t->SetReleaseDispatcher == null) && !ReleaseNative.Available)
            throw new KilnUnavailableException(SpellsNative.RowRelease, "SpellEvents.OnCast: " + SpellsNative.Why() + "; " + _releaseDetail);
    }

    private static void CheckImpacts()
    {
        if (_attachments == null && AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeDetach)) == null)
            throw new KilnUnavailableException(AbilitiesCaps.NativesAttach, "kiln.abilities is older than 0.2.0-dev.29");
    }

    private static void EnsurePhases()
    {
        if (_phasesSet || _phasesWaiting) return;
        var t = SpellsNative.T;
        if (t == null || t->SetPhaseDispatcher == null) throw new KilnUnavailableException(SpellsNative.RowPhases, "SpellEvents: " + SpellsNative.Why());
        if (LinksWait)
        {
            if (!JoinedClient && SpellsNative.Read() is not { PhasesAvailable: 1 })
                throw new KilnUnavailableException(SpellsNative.RowPhases, "SpellEvents: " + SpellsNative.Why());
            // the staff's weapon type by name, refused at once as on a server (the game's reflection is read at boot, so a
            // client has it in the menu too; without kiln.types the link's own check decides at the world's step)
            if (!JoinedClient && GameTypes.Available && StaffMaskOf() is null)
                throw new KilnUnavailableException(SpellsNative.RowPhases, "SpellEvents: keen::ranged_weapon::WeaponType has no Staff in this build's reflection");
            _phasesWaiting = true;
            ServerWorldLinks.Wait("SpellEvents.OnCastStart/OnCastReady", InstallPhasesWaiting);
            return;
        }
        SetPhases(t);
    }

    // the staff mask (by name from this build's reflection) and the dispatcher; on the server world's thread
    private static void SetPhases(SpellsNative.Table* t)
    {
        if (StaffMaskOf() is not { } mask) throw new KilnUnavailableException(SpellsNative.RowPhases, "SpellEvents: keen::ranged_weapon::WeaponType has no Staff in this build's reflection");
        var rc = t->SetPhaseDispatcher(&PhaseDispatch, null, mask);
        if (rc == SpellsNative.ErrWrongThread) throw new InvalidOperationException("SpellEvents must be called on the tick thread");
        if (rc != SpellsNative.Ok) throw new KilnUnavailableException(SpellsNative.RowPhases, "SpellEvents: " + SpellsNative.Why());
        _phasesSet = true;
        _phaseDetail = "";
    }

    private static bool InstallPhasesWaiting()
    {
        lock (Gate)
        {
            _phasesWaiting = false;
            if (_phasesSet || (Starts.Items.Length == 0 && Readies.Items.Length == 0)) return false;
            var t = SpellsNative.T;
            try
            {
                if (t == null || t->SetPhaseDispatcher == null) throw new KilnUnavailableException(SpellsNative.RowPhases, SpellsNative.Why());
                SetPhases(t);
                return true;
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
            {
                _phaseDetail = "start and ready: " + e.Message;
                throw;
            }
        }
    }

    // The two release links, each on its own: the last OnCast handler leaving takes the OnRelease bridge off on any thread
    // but the SpawnImpact link only on the server world's thread (ReleaseIdle), so the next subscription may find one of
    // them still in (or still waiting) and the other gone.
    private static void EnsureReleases()
    {
        var t = SpellsNative.T;
        if (!_impactReleaseSet && !_impactReleaseWaiting)
        {
            if (LinksWait)
            {
                if (t != null && t->SetReleaseDispatcher != null && (JoinedClient || SpellsNative.Read() is { ReleaseAvailable: 1 }))
                {
                    _impactReleaseWaiting = true;
                    ServerWorldLinks.Wait("SpellEvents.OnCast", InstallReleaseWaiting);
                }
            }
            else if (t != null && t->SetReleaseDispatcher != null && t->SetReleaseDispatcher(&ReleaseDispatch, null) == SpellsNative.Ok)
            {
                _impactReleaseSet = true;
            }
        }
        if (_onRelease == null)
        {
            try
            {
                // Kiln's own handler (no mod owns it), after every mod's OnRelease handler whatever its priority: a spell's
                // decision is the last word. Off the server world's thread its link waits there too.
                _onRelease = Combat.OnReleaseLast(OnReleaseBridge);
                _releaseDetail = "";
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
            {
                _releaseDetail = "projectile releases: " + e.Message;
            }
        }
        if (!_impactReleaseSet && !_impactReleaseWaiting && _onRelease == null)
            throw new KilnUnavailableException(SpellsNative.RowRelease, "SpellEvents.OnCast: " + SpellsNative.Why() + "; " + _releaseDetail);
    }

    private static bool InstallReleaseWaiting()
    {
        lock (Gate)
        {
            _impactReleaseWaiting = false;
            if (_impactReleaseSet || Casts.Items.Length == 0) return false;
            var t = SpellsNative.T;
            if (t != null && t->SetReleaseDispatcher != null && t->SetReleaseDispatcher(&ReleaseDispatch, null) == SpellsNative.Ok)
            {
                _impactReleaseSet = true;
                return true;
            }
            throw new InvalidOperationException("SpawnImpact releases: " + SpellsNative.Why());
        }
    }

    private static void EnsureImpacts()
    {
        if (_attachments != null) return;
        var list = new System.Collections.Generic.List<IDisposable>();
        try
        {
            foreach (var (hash, stage, h) in new (uint, NativeStage, NativeWrapHandler)[]
                     {
                         (Abilities.DamageHash, NativeStage.Before, OnApplyDamage),
                         (ApplyBuffHash, NativeStage.Before, OnApplyBuff),
                         (CollisionsHash, NativeStage.After, OnCollision),
                     })
            {
                var r = AbilitiesDispatch.Attach(hash, 0, 0, stage, int.MinValue / 2, h, null);
                if (!r.Ok) throw new KilnUnavailableException(AbilitiesCaps.NativesAttach, $"SpellEvents.OnImpact: {Abilities.Natives.NameOf(hash)}: {r.Reason}");
                list.Add(r.Handle!);
            }
        }
        catch
        {
            foreach (var d in list) d.Dispose();
            throw;
        }
        _attachments = list.ToArray();
        _impactDetail = "";
    }

    // the links go when the last handler of their kind leaves (on the server world's thread; elsewhere they stay and find
    // none; one still waiting there finds no handler and stays out)
    private static void ReleaseIdle()
    {
        if (Casts.Items.Length == 0 && _onRelease != null)
        {
            _onRelease.Dispose();  // Combat.OnRelease's own handle: any thread
            _onRelease = null;
        }
        if (Impacts.Items.Length == 0 && _attachments != null)
        {
            foreach (var d in _attachments) d.Dispose();  // Kiln.Abilities' handles: any thread (detached there in the next Pre)
            _attachments = null;
        }
        if (!ServerWorldLinks.Here) return;
        var t = SpellsNative.T;
        if (_phasesSet && Starts.Items.Length == 0 && Readies.Items.Length == 0 && t != null && t->SetPhaseDispatcher(null, null, 0) == SpellsNative.Ok)
            _phasesSet = false;
        if (Casts.Items.Length == 0 && _impactReleaseSet && t != null && t->SetReleaseDispatcher(null, null) == SpellsNative.Ok)
            _impactReleaseSet = false;
    }

    /// <summary>What SpellEvents can do here and what it has done. Any thread.</summary>
    public static SpellEventsStatus Status
    {
        get
        {
            var s = SpellsNative.Read();
            var detail = new StringBuilder();
            if (s is { } st && SpellsNative.Detail(st) is { Length: > 0 } d) detail.Append(d);
            else if (s == null) detail.Append(SpellsNative.Why());
            foreach (var x in new[] { _phaseDetail, _releaseDetail, _impactDetail })
                if (x.Length > 0) detail.Append(detail.Length > 0 ? "; " : "").Append(x);
            return new SpellEventsStatus(s?.PhasesAvailable == 1, _releaseDetail.Length == 0 && Capabilities.Is("combat.release"),
                s?.ReleaseAvailable == 1, AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeDetach)) != null, s?.RefundsAvailable == 1,
                detail.ToString(), s?.Phases ?? 0, s?.Canceled ?? 0, s?.Releases ?? 0, s?.Faults ?? 0, s?.Refunds ?? 0, s?.PaymentsSkipped ?? 0);
        }
    }

    // ------------------------------------------------------------------------------------------ the catalog -----
    // The game's Spell equipment slot's items (player spells and creatures' spell ammunition) and every item's debug name
    // for the events' names; rebuilt on the tick thread while handlers listen (the items load a few seconds into a world).

    private sealed record Catalog(FrozenSet<uint> SpellItems, FrozenDictionary<uint, string> Names, int ItemCount);
    private static Catalog _catalog = new(FrozenSet<uint>.Empty, FrozenDictionary<uint, string>.Empty, 0);
    private static long _catalogAt;

    /// <summary>True when <paramref name="item"/> is in the game's Spell equipment slot: a staff's spell (or a creature's
    /// spell ammunition). False until the world's items have loaded. Any thread.</summary>
    public static bool IsSpell(ItemId item) => _catalog.SpellItems.Contains(item.Value);

    internal static string NameOf(ItemId item) =>
        item.IsNone ? DisplayNames.NoItem : DisplayNames.ItemAsShown(item.Value, _catalog.Names.GetValueOrDefault(item.Value)).Name;

    internal const string NpcMagicName = "Magic";

    // a spell's release or impact by its items: spell-slot ammunition (nothing before the catalog is in: a bow's arrow is
    // ammunition too)
    private static bool SpellAmmo(uint ammo) => ammo != 0 && _catalog.SpellItems.Contains(ammo);

    // a staff's phase (the native link only hands staffs over): its ammunition is the spell; before the catalog is in, any
    internal static bool StaffSpell(uint ammo) => ammo != 0 && (_catalog.ItemCount == 0 || _catalog.SpellItems.Contains(ammo));

    private static void RefreshCatalog()
    {
        RefreshStates();
        RefreshSpawnModes();
        var now = Environment.TickCount64;
        if (_catalog.ItemCount != 0 && now - _catalogAt < 30_000) return;
        _catalogAt = now;
        try
        {
            var all = Items.All;
            if (all.Count == 0 || all.Count == _catalog.ItemCount) return;
            if (SlotValue("keen::EquipmentSlotType", "Spell") is not { } spell) return;
            _catalog = new Catalog(all.Where(i => i.EquipSlot == spell).Select(i => i.Id.Value).ToFrozenSet(),
                all.GroupBy(i => i.Id.Value).ToFrozenDictionary(g => g.Key, g => g.First().Name), all.Count);
        }
        catch (Exception)
        {
            // kiln.items or kiln.types not there (yet): names fall back to ids, every staff ammunition counts as a spell
        }
    }

    private static long? SlotValue(string type, string name) =>
        GameTypes.Find(type)?.EnumValues.FirstOrDefault(v => v.Name == name) is { Name: not null } v ? v.Value : null;

    // 1 << keen::ranged_weapon::WeaponType Staff, by name (the native dispatcher's mask); the contract tests swap it
    internal static Func<uint?> StaffMaskOf = DefaultStaffMask;
    private static uint? DefaultStaffMask() => SlotValue("keen::ranged_weapon::WeaponType", "Staff") is { } v and >= 0 and < 8 ? 1u << (int)v : null;

    // keen::ranged_weapon::State's Holster and Aim (byte.MaxValue: not known yet); looked up on the tick thread with the
    // catalog, read on the job threads
    private static volatile int _stHolster = byte.MaxValue, _stAim = byte.MaxValue;
    // a start whose old state is neither Holster nor Aim follows a fire (the button held for the next cast)
    internal static bool IsFiringState(byte old)
    {
        var (h, a) = (_stHolster, _stAim);
        return h != byte.MaxValue && old != h && old != a;
    }

    private static void RefreshStates()
    {
        if (_stHolster != byte.MaxValue) return;
        if (SlotValue("keen::ranged_weapon::State", "Holster") is { } h and >= 0 and < byte.MaxValue &&
            SlotValue("keen::ranged_weapon::State", "Aim") is { } a and >= 0 and < byte.MaxValue)
        {
            _stAim = (int)a;
            _stHolster = (int)h;
        }
    }

    // keen::actor::SpawnEntityTransform's names by value (built on the tick thread with the catalog; empty until then)
    private static FrozenDictionary<byte, string> _spawnModes = FrozenDictionary<byte, string>.Empty;
    internal static string SpawnModeName(byte value) =>
        _spawnModes.GetValueOrDefault(value) ?? value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static void RefreshSpawnModes()
    {
        if (_spawnModes.Count != 0 || GameTypes.Find("keen::actor::SpawnEntityTransform") is not { } t) return;
        _spawnModes = t.EnumValues.Where(v => v.Value is >= 0 and <= 255).GroupBy(v => (byte)v.Value)
            .ToFrozenDictionary(g => g.Key, g => g.First().Name);
    }

    private static uint _magicBit;
    private static int _magicTried;
    // bit Magic of the game's attack category mask, by name (looked up once; 0 when the reflection has none)
    private static uint MagicBit()
    {
        if (Volatile.Read(ref _magicTried) != 0) return _magicBit;
        if (SlotValue("keen::impact::AttackCategory", "Magic") is { } v and >= 0 and < 32) _magicBit = 1u << (int)v;
        if (GameTypes.Available) Volatile.Write(ref _magicTried, 1);
        return _magicBit;
    }

    // ----------------------------------------------------------------------------------------------- the aim ----
    // The players' cameras read on the tick thread (PlayerStates.AimOf is tick-only): the events' Aim is the one of the
    // step's start. A small array (one entry per player, searched in order) replaced whole each step; the job threads read
    // the one published last.

    private static (uint Player, PlayerAim Aim)[] _aims = [];
    private static bool _aimOff;

    internal static PlayerAim? AimOf(EntityId player)
    {
        foreach (var (id, aim) in _aims)
            if (id == player.Value) return aim;
        return null;
    }

    private static void RefreshAims()
    {
        if (_aimOff || (Starts.Items.Length == 0 && Readies.Items.Length == 0 && Casts.Items.Length == 0))
        {
            if (_aims.Length != 0) _aims = [];
            return;
        }
        try
        {
            var all = Players.All;
            var next = new (uint, PlayerAim)[all.Count];
            var n = 0;
            foreach (var p in all)
                if (PlayerStates.AimOf(p.Entity) is { } a) next[n++] = (p.Entity.Value, a);
            _aims = n == next.Length ? next : next[..n];
        }
        catch (KilnUnavailableException)
        {
            _aimOff = true;  // players.aim is off on this build: Aim stays null
        }
        catch (InvalidOperationException)
        {
            // no world in play this step: try again next one
        }
    }

    private static int _tickHooked;
    private static void EnsureTick()
    {
        if (Interlocked.Exchange(ref _tickHooked, 1) != 0) return;
        AbilitiesDispatch.Ensure();
        AbilitiesDispatch.Tick += _ =>
        {
            if (Starts.Items.Length + Readies.Items.Length + Casts.Items.Length + Impacts.Items.Length == 0) return;
            RefreshCatalog();
            RefreshAims();
        };
        RefreshCatalog();
    }

    // ------------------------------------------------------------------------------------- the dispatchers ------

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PhaseDispatch(SpellsNative.Phase* p, void* user)
    {
        try
        {
            RunPhase(p);
        }
        catch
        {
            // never throw into native code
        }
    }

    internal static void RunPhase(SpellsNative.Phase* p)
    {
        if (!StaffSpell(p->Ammo)) return;  // a staff with no spell (its out-of-ammunition attack)
        var outer = ModAttribution.Capture();
        try
        {
            if (p->Kind == SpellsNative.PhaseStart)
            {
                foreach (var e in Starts.Items)
                {
                    if (!e.Active || e.Mod is { Alive: false }) continue;
                    using var admission = ModAttribution.Admit(e.Mod);
                    if (admission.Refused) continue;
                    outer.SwitchTo(e.Mod);
                    var (decision, charge, fire) = (p->Decision, p->ChargeNs, p->FireNs);
                    try
                    {
                        var ev = new SpellCastStartEvent(p);
                        e.Handler(ref ev);
                    }
                    catch (Exception ex)
                    {
                        (p->Decision, p->ChargeNs, p->FireNs) = (decision, charge, fire);
                        Fault(e, "OnCastStart", ex);
                    }
                }
            }
            else if (p->Kind == SpellsNative.PhaseReady)
            {
                foreach (var e in Readies.Items)
                {
                    if (!e.Active || e.Mod is { Alive: false }) continue;
                    using var admission = ModAttribution.Admit(e.Mod);
                    if (admission.Refused) continue;
                    outer.SwitchTo(e.Mod);
                    var decision = p->Decision;
                    try
                    {
                        var ev = new SpellCastReadyEvent(p);
                        e.Handler(ref ev);
                    }
                    catch (Exception ex)
                    {
                        p->Decision = decision;
                        Fault(e, "OnCastReady", ex);
                    }
                }
            }
        }
        finally
        {
            outer.Restore();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ReleaseDispatch(SpellsNative.Release* r, void* user)
    {
        try
        {
            if (SpellAmmo(r->Ammo)) RunCast(new SpellCastEvent(r));
        }
        catch
        {
            // never throw into native code
        }
    }

    private static void OnReleaseBridge(ref ReleaseEvent release)
    {
        if (Casts.Items.Length == 0 || !SpellAmmo(release.Ammo.Value)) return;
        RunCast(new SpellCastEvent(release));
    }

    internal static void RunCast(SpellCastEvent ev)
    {
        // a cancelled spell gives its costs of the step back unless a handler says otherwise; a release a Combat.OnRelease
        // handler already refused keeps that handler's choice
        if (!ev.IsCanceled) ev.Refund = true;
        var outer = ModAttribution.Capture();
        try
        {
            foreach (var e in Casts.Items)
            {
                if (!e.Active || e.Mod is { Alive: false }) continue;
                using var admission = ModAttribution.Admit(e.Mod);
                if (admission.Refused) continue;
                outer.SwitchTo(e.Mod);
                var (count, spread, direction, speed, refund) = (ev.Count, ev.Spread, ev.Direction, ev.SpeedScale, ev.Refund);
                try
                {
                    e.Handler(ref ev);
                }
                catch (Exception ex)
                {
                    (ev.Count, ev.Spread, ev.Direction, ev.SpeedScale, ev.Refund) = (count, spread, direction, speed, refund);
                    Fault(e, "OnCast", ex);
                }
            }
        }
        finally
        {
            outer.Restore();
        }
    }

    // ------------------------------------------------------------------------------------------- the impacts ----

    internal const uint ApplyBuffHash = 0x91f30b26;   // FNV-1a-32("ApplyBuff"), the game's applyBuff native
    internal const uint CollisionsHash = 0xd0a532b0;  // FNV-1a-32("ForEachCollisionInStream")

    private static readonly byte[] ItemConfigName = Encoding.UTF8.GetBytes("ImpactItemConfig");
    private static readonly byte[] HierarchyName = Encoding.UTF8.GetBytes("ImpactHierarchy");
    private static readonly byte[] ActorName = Encoding.UTF8.GetBytes("Actor");
    private static int _itemConfigAmmo = -1, _itemConfigUsed, _itemConfigSize, _hierarchyRoot, _hierarchySize;

    // keen::ecs::ImpactItemConfig's usedItem / ammunitionItem item ids and ImpactHierarchy's rootImpactId, by name
    private static bool Layout()
    {
        if (_itemConfigAmmo >= 0) return true;
        var ic = GameTypes.Find("keen::ecs::ImpactItemConfig");
        var info = GameTypes.Find("keen::ItemInstanceInfo");
        var ih = GameTypes.Find("keen::ecs::ImpactHierarchy");
        if (ic?.Field("usedItem") is not { } used || ic.Field("ammunitionItem") is not { } ammo || info?.Field("itemId") is not { } id ||
            ih?.Field("rootImpactId") is not { } root || ic.Size is <= 0 or > 64 || ih.Size is <= 0 or > 64)
            return false;
        _itemConfigUsed = used.Offset + id.Offset;
        _itemConfigSize = ic.Size;
        _hierarchyRoot = root.Offset;
        _hierarchySize = ih.Size;
        _itemConfigAmmo = ammo.Offset + id.Offset;
        return true;
    }

    // The delivery's spell, staff and caster: (spell, staff, caster); false when it is no spell's.
    private static bool Identify(NativeCall call, bool magicHit, out uint spell, out uint staff, out EntityId caster)
    {
        spell = staff = 0;
        caster = EntityId.None;
        if (!Layout()) return false;
        var self = call.Self;
        Span<byte> cfg = stackalloc byte[64];
        cfg = cfg[.._itemConfigSize];
        if (NativeEcs.Read(call, ItemConfigName, self, cfg))
        {
            spell = BitConverter.ToUInt32(cfg[_itemConfigAmmo..]);
            staff = BitConverter.ToUInt32(cfg[_itemConfigUsed..]);
        }
        Span<byte> h = stackalloc byte[64];
        h = h[.._hierarchySize];
        if (NativeEcs.Read(call, HierarchyName, self, h)) caster = new EntityId(BitConverter.ToUInt32(h[_hierarchyRoot..]));
        if (caster.IsNone) caster = self;
        if (SpellAmmo(spell)) return caster.IsPlayer || IsActor(call, caster);
        spell = 0;
        // a creature's magic hit with no spell item
        return magicHit && !caster.IsPlayer && IsActor(call, caster);
    }

    private static bool IsActor(NativeCall call, EntityId e)
    {
        Span<byte> one = stackalloc byte[1];
        return NativeEcs.Read(call, ActorName, e, one);
    }

    internal static uint Mask(ReadOnlySpan<byte> b) =>
        b.Length >= 4 ? BitConverter.ToUInt32(b) : b.Length == 2 ? BitConverter.ToUInt16(b) : b.Length == 1 ? b[0] : 0u;

    internal static Vector3? Float3(ReadOnlySpan<byte> b) =>
        b.Length >= 12 ? new Vector3(BitConverter.ToSingle(b), BitConverter.ToSingle(b[4..]), BitConverter.ToSingle(b[8..])) : null;

    private static void OnApplyDamage(ref NativeCall call)
    {
        if (Impacts.Items.Length == 0 || call.Decided) return;
        var magic = MagicBit() is var m && m != 0 && (Mask(call.BytesCore(15)) & m) != 0;
        if (!Identify(call, magic, out var spell, out var staff, out var caster)) return;
        var kind = DamageSetup.From(call.BytesCore(14)).Healing > 0 ? SpellImpactKind.Heal : SpellImpactKind.Hit;
        RunImpact(call, kind, caster, spell, staff, call.GetEntity(2));
    }

    private static void OnApplyBuff(ref NativeCall call)
    {
        if (Impacts.Items.Length == 0 || call.Decided) return;
        if (!Identify(call, false, out var spell, out var staff, out var caster) || spell == 0) return;
        RunImpact(call, SpellImpactKind.Buff, caster, spell, staff, call.GetEntity(1));
    }

    // ---- one impact per creature: a weak spot's hit is its creature's (since 0.2.0-dev.32.37) --------------------------

    private static readonly byte[] CombatFlagsName = Encoding.UTF8.GetBytes("CombatFlags");
    private static int _propagateAt = -2, _flagsSize, _parentAt, _parentHierarchySize;

    /// <summary>Tests: the creature a part belongs to (the game's answer: <see cref="RootOf"/>).</summary>
    internal static Func<EntityId, EntityId>? RootOverride;

    /// <summary>Tests: the step impacts are counted in (<see cref="AbilitiesDispatch.Step"/>).</summary>
    internal static Func<ulong>? StepOverride;

    // The creature a weak spot (or another part) belongs to: a part passes its hits on (CombatFlags.propagateHits) to the parent its
    // ImpactHierarchy names, as the game's hit conclusion does; the entity itself when it is no part (or the layout is not known).
    private static EntityId RootOf(NativeCall call, EntityId target)
    {
        if (RootOverride is { } o) return o(target);
        if (target.IsNone || !PartLayout()) return target;
        Span<byte> flags = stackalloc byte[64];
        flags = flags[.._flagsSize];
        Span<byte> h = stackalloc byte[64];
        h = h[.._parentHierarchySize];
        var at = target;
        for (var depth = 0; depth < 4; depth++)
        {
            if (!NativeEcs.Read(call, CombatFlagsName, at, flags) || flags[_propagateAt] == 0) break;
            if (!NativeEcs.Read(call, HierarchyName, at, h)) break;
            var parent = new EntityId(BitConverter.ToUInt32(h[_parentAt..]));
            if (parent.IsNone || parent == at) break;
            at = parent;
        }
        return at;
    }

    private static bool PartLayout()
    {
        if (_propagateAt >= 0) return true;
        if (_propagateAt == -1) return false;
        var cf = GameTypes.Find("keen::ecs::CombatFlags");
        var ih = GameTypes.Find("keen::ecs::ImpactHierarchy");
        if (cf?.Field("propagateHits") is not { } p || ih?.Field("parentImpactId") is not { } parent || cf.Size is <= 0 or > 64 || ih.Size is <= 0 or > 64 ||
            p.Offset >= cf.Size || parent.Offset + 4 > ih.Size)
        {
            _propagateAt = -1;
            return false;
        }
        _flagsSize = cf.Size;
        _parentAt = parent.Offset;
        _parentHierarchySize = ih.Size;
        _propagateAt = p.Offset;
        return true;
    }

    // The impacts handled this step, per (impact, creature, hit or buff): whether they were cancelled, for the same hit's other parts. Only this
    // step's are kept (the table is cleared when the step moves on, so nothing outlives a world, a mod or a tick), and a hit with no impact id
    // is never matched with another (nothing says its parts belong together).
    private static readonly Dictionary<(uint Impact, uint Root, bool Buff), bool> Seen = new();
    private static ulong _seenStep;

    private static ulong ImpactStep => StepOverride?.Invoke() ?? Volatile.Read(ref AbilitiesDispatch.Step);

    // Null: the first impact of this hit on its creature (remembered); else whether that first one was cancelled.
    private static bool? Repeat(uint impact, EntityId root, bool buff, ulong step)
    {
        if (impact == 0) return null;
        lock (Seen)
        {
            if (step != _seenStep)
            {
                Seen.Clear();
                _seenStep = step;
            }
            if (Seen.TryGetValue((impact, root.Value, buff), out var canceled)) return canceled;
            Seen[(impact, root.Value, buff)] = false;
            return null;
        }
    }

    private static void Decided(uint impact, EntityId root, bool buff, ulong step, bool canceled)
    {
        if (!canceled || impact == 0) return;
        lock (Seen)
            if (step == _seenStep) Seen[(impact, root.Value, buff)] = true;
    }

    // After: a collision was fetched (value 1). A touch of the world (terrain, water, a wall, a prop) is one with no other
    // entity, or (where the program does not read the other entity, as the game's fireball does not) one the game says is no
    // combat target (argument 7, isCombatTarget). A program that reads neither is not reported. A delivery's touches of one step
    // are one landing: a program that reads its whole stream (the game's wand bolts; Kiln's projectiles since 0.2.0-dev.32.37, which
    // strike the step's creatures first) can read the ground and a wall in one step, and only the first is reported.
    private static void OnCollision(ref NativeCall call)
    {
        if (Impacts.Items.Length == 0 || call.ResultValue == 0) return;
        if (call.IsConnected(0) ? !call.GetEntity(0).IsNone : !call.IsConnected(7) || Mask(call.BytesCore(7)) != 0) return;
        if (!Identify(call, false, out var spell, out var staff, out var caster) || spell == 0) return;
        var step = ImpactStep;
        if (LandedAlready(call.Self, step)) return;
        var canceled = RunImpact(call, SpellImpactKind.Landed, caster, spell, staff);
        if (canceled) call.Return(0);  // the program's loop ends here for this step: the delivery passes through
        else Landing(call.Self, step);
    }

    // The deliveries whose world touch was reported and let stand this step (cleared when the step moves on, as Seen is).
    private static readonly HashSet<uint> LandedNow = new();
    private static ulong _landedStep;

    // True: a touch of this delivery was reported and let stand this step already, so this one is the same landing.
    internal static bool LandedAlready(EntityId delivery, ulong step)
    {
        lock (LandedNow)
        {
            if (step != _landedStep)
            {
                LandedNow.Clear();
                _landedStep = step;
            }
            return LandedNow.Contains(delivery.Value);
        }
    }

    internal static void Landing(EntityId delivery, ulong step)
    {
        lock (LandedNow)
            if (step == _landedStep) LandedNow.Add(delivery.Value);
    }

    internal static bool RunImpact(NativeCall call, SpellImpactKind kind, EntityId caster, uint spell, uint staff, EntityId target = default)
    {
        var canceled = false;
        // a creature's part: one impact per creature and hit (since 0.2.0-dev.32.37)
        var root = target;
        bool? repeat = null;
        var buff = kind == SpellImpactKind.Buff;
        var step = 0UL;
        if (!target.IsNone)
        {
            root = RootOf(call, target);
            step = ImpactStep;
            repeat = Repeat(call.ImpactId, root, buff, step);
            if (repeat == true)
            {
                // the hit was cancelled on its first part: on this one too
                canceled = true;
                if (!call.Decided) call.Cancel();
            }
        }
        var outer = ModAttribution.Capture();
        try
        {
            foreach (var e in Impacts.Items)
            {
                if (!e.Active || e.Mod is { Alive: false } || (repeat != null && !e.EachPart)) continue;
                using var admission = ModAttribution.Admit(e.Mod);
                if (admission.Refused) continue;
                outer.SwitchTo(e.Mod);
                try
                {
                    var ev = new SpellImpactEvent(call, kind, caster, spell, staff, ref canceled, root, target, repeat != null);
                    e.Handler(ref ev);
                }
                catch (Exception ex)
                {
                    Fault(e, "OnImpact", ex);
                }
            }
        }
        finally
        {
            outer.Restore();
        }
        if (repeat == null && !target.IsNone) Decided(call.ImpactId, root, buff, step, canceled);
        return canceled;
    }

    private static void Fault<T>(Entry<T> e, string what, Exception ex) where T : Delegate
    {
        if (Interlocked.Increment(ref e.Faults) > 3) return;
        var text = $"SpellEvents: an {what} handler threw: {ex.GetType().Name}: {ex.Message}";
        if (e.Mod != null) e.Mod.Log.Error(text);
        else Backend.Current.Log(0, LogLevel.Error, text);
    }

    // the contract tests: every handler and link forgotten
    internal static void ResetForTest()
    {
        lock (Gate)
        {
            foreach (var x in Starts.Items) x.Active = false;
            foreach (var x in Readies.Items) x.Active = false;
            foreach (var x in Casts.Items) x.Active = false;
            foreach (var x in Impacts.Items) x.Active = false;
            Starts.Items = [];
            Readies.Items = [];
            Casts.Items = [];
            Impacts.Items = [];
            _phasesSet = _impactReleaseSet = _phasesWaiting = _impactReleaseWaiting = false;
            _onRelease = null;
            _attachments = null;
            _phaseDetail = _releaseDetail = _impactDetail = "";
            _aims = [];
            _catalog = new(FrozenSet<uint>.Empty, FrozenDictionary<uint, string>.Empty, 0);
        }
        lock (Seen)
        {
            Seen.Clear();
            _seenStep = 0;
        }
        lock (LandedNow)
        {
            LandedNow.Clear();
            _landedStep = 0;
        }
        RootOverride = null;
        StepOverride = null;
    }

    internal static void SetCatalogForTest(IEnumerable<uint> spells, IReadOnlyDictionary<uint, string> names)
    {
        _catalog = new(spells.ToFrozenSet(), names.ToFrozenDictionary(), Math.Max(1, names.Count));
        _catalogAt = Environment.TickCount64;  // no refresh from the (absent) item registry for 30 s
    }
}
