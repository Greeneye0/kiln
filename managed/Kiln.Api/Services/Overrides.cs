// SPDX-License-Identifier: MIT
// Reversible overrides with claims: a change a mod makes to something shared (a field of a game resource, or anything it
// can undo with a delegate) is a claim. Claims are per mod, a thing two mods want gets a clear logged answer, and
// every claim of a mod is given back when it unloads or asks. The model is ShroudForge's `runtime.overrides` (claims,
// apply, restore all), written for Kiln's own services. Guide: docs/kiln/modding/typed-fields.md ("Any resource").
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What happened to a claim.</summary>
public enum OverrideStatus
{
    /// <summary>The change is in effect (a claim you already held was updated).</summary>
    Applied,
    /// <summary>Another mod holds the thing: nothing changed.</summary>
    Conflict,
    /// <summary>There is no such resource: nothing changed.</summary>
    NotFound,
    /// <summary>The game side is not there (an unknown game build, a client without Kiln) or refused the change, or the calling
    /// mod has unloaded (since 1.0): nothing changed.</summary>
    Unavailable,
}

/// <summary>The answer to a claim. <see cref="Message"/> says it in a sentence and is also in the log.</summary>
/// <param name="Status">What happened.</param>
/// <param name="Message">A sentence for the log or the player.</param>
/// <param name="HeldBy">For <see cref="OverrideStatus.Conflict"/>: the id of the mod that holds the thing.</param>
public sealed record OverrideResult(OverrideStatus Status, string Message, string? HeldBy = null)
{
    /// <summary>True when <see cref="Status"/> is <see cref="OverrideStatus.Applied"/>.</summary>
    public bool Ok => Status == OverrideStatus.Applied;
    // A field edit Kiln up to 0.2.0-dev.33.21 called applied although the game never got it. The indexer logs it and does not
    // throw: a mod that loaded then still loads.
    internal bool LogOnly { get; init; }
    /// <summary>The status and the message.</summary>
    public override string ToString() => $"{Status}: {Message}";
}

/// <summary>One claim in force (<see cref="Overrides.Active"/>).</summary>
/// <param name="Mod">The mod that holds it ("kiln" for Kiln's own tools).</param>
/// <param name="Target">What it holds: the name given to <see cref="Overrides.Claim"/>, or a resource.</param>
/// <param name="Detail">For a resource field: its path and value. Empty for a claim made with <see cref="Overrides.Claim"/>.</param>
public sealed record OverrideInfo(string Mod, string Target, string Detail);

/// <summary>
/// Changes a mod makes to shared things, each with a way back. Two kinds of claim:
/// <list type="bullet">
/// <item>a field of a game resource: <see cref="ReflectedResource.Set"/> (and the indexer) claim it, <see cref="ReflectedResource.Restore(string)"/> gives it back;</item>
/// <item>anything else you can undo: <see cref="Claim"/> takes a name, runs your <c>apply</c> and remembers your <c>restore</c>.</item>
/// </list>
/// Claims belong to the calling mod. When a mod unloads, every claim it holds is given back, in reverse order. When two mods
/// want the same thing the first keeps it: the second gets <see cref="OverrideStatus.Conflict"/> and a warning in its
/// log that names both. Several mods can change different fields of one resource: the game gets all of them, and a mod that
/// restores or unloads takes out only its own. Thread-safe, with one rule: a change belongs to the mod whose code runs on
/// the calling thread. On a background thread no mod is running, so <see cref="Claim"/>, <see cref="Release"/> and
/// <see cref="RestoreAll"/> throw <see cref="InvalidOperationException"/> there; a <see cref="ReflectedResource"/> your mod got
/// in its own code keeps your mod and may be changed from any thread.
/// Code of a mod that has unloaded (its thread, a timer, the rest of an await) changes and gives back nothing, without an
/// exception (since 1.0): <see cref="OverrideStatus.Unavailable"/>, false or 0, and one log line says so.
/// Apply and restore callbacks are serialized with claim changes; do not wait for another thread that is changing claims. A
/// field change made inside them is refused (<see cref="OverrideStatus.Unavailable"/>) while kiln.content runs a data pack's
/// section on another thread that waits for Overrides.
/// </summary>
/// <example>
/// <code>
/// var r = Overrides.Claim("mymod:damage-scale", () =&gt; Scale = 2f, () =&gt; Scale = 1f);
/// if (!r.Ok) Log.Warn(r.Message);                  // another mod has it
/// Overrides.RestoreAll();                          // or let the unload do it
/// </code>
/// </example>
public static class Overrides
{
    private static readonly object Gate = new();
    private static long _seq;
    private static readonly Dictionary<string, GenericClaim> Generic = new(StringComparer.Ordinal);
    private static readonly Dictionary<ResourceId, ResourceState> Resources = new();
    private static readonly HashSet<ModContext> Hooked = new();

    // What the pure reads (HolderOf, Active, FieldHolder, OriginalBytes) see. They never take Gate, so a Claim's apply or restore
    // that hangs holds up no read. Immutable, and a change replaces only the entries it touched: a mod that sets thousands of
    // fields pays for each of them once. Written under Gate, after the change (Publish...).
    private sealed record ResourceView(byte[] Original, byte[]? Shown, GameType Type, FieldClaim[] Claims);
    private sealed record ReadView(ImmutableDictionary<string, GenericClaim> Generic, ImmutableDictionary<ResourceId, ResourceView> Resources);

    private static readonly ReadView NoClaims = new(
        ImmutableDictionary.Create<string, GenericClaim>(StringComparer.Ordinal), ImmutableDictionary<ResourceId, ResourceView>.Empty);
    private static ReadView _view = NoClaims;

    private static void PublishGeneric(string target) =>
        Volatile.Write(ref _view, _view with
        {
            Generic = Generic.TryGetValue(target, out var c) ? _view.Generic.SetItem(target, c) : _view.Generic.Remove(target),
        });

    private static void PublishFields(params ReadOnlySpan<ResourceId> changed)
    {
        var resources = _view.Resources;
        foreach (var id in changed)
            resources = Resources.TryGetValue(id, out var st)
                ? resources.SetItem(id, new ResourceView(st.Original, st.Shown, st.Type, st.Claims.ToArray()))
                : resources.Remove(id);
        Volatile.Write(ref _view, _view with { Resources = resources });
    }

    // ---- Gate and kiln.content's store lock -------------------------------------------------------------------------
    // A field change puts through kiln.content (ResourceRules), which takes its store lock. A pack section's code runs under the
    // store lock and may call Overrides (Gate). A mod's own code runs under Gate (a Claim's apply or restore) and may take the store
    // lock (a Content write, a field change). Before 1.0 a field change never took the store lock, so:
    // - a field change takes both and never waits for one while it holds the other (EnterFields): it closes no cycle;
    // - inside a Claim's apply or restore (this thread holds Gate) it waits for the store lock only while no thread that holds it
    //   waits for Gate: that wait would never end, so the change is refused instead (FieldsRefused);
    // - a thread that holds the store lock (kiln.content's code) and waits for Gate says so while it waits (EnterGate).
    // Mod code on both sides (a section calling Overrides while a Claim's apply writes Content) can wait for ever, as before 1.0.
    private static int _storeHoldersAtGate;

    private readonly struct Locked : IDisposable
    {
        private readonly bool _gate;
        private readonly ResourceRules.Held _store;

        public Locked(bool gate, ResourceRules.Held store) => (_gate, _store) = (gate, store);

        public bool Refused => !_gate;

        public void Dispose()
        {
            if (_gate) Monitor.Exit(Gate);
            _store.Dispose();
        }
    }

    // Gate alone: state that puts nothing through kiln.content, and a mod's own apply and restore code.
    private static Locked EnterGate()
    {
        if (!Monitor.TryEnter(Gate))
        {
            var underStore = ResourceRules.HeldHere();
            if (underStore) Interlocked.Increment(ref _storeHoldersAtGate);
            try { Monitor.Enter(Gate); }
            finally { if (underStore) Interlocked.Decrement(ref _storeHoldersAtGate); }
        }
        return new Locked(true, default);
    }

    // kiln.content's store lock and Gate, for a change that puts through kiln.content. Refused: nothing is held.
    private static Locked EnterFields()
    {
        if (!ResourceRules.Present) return EnterGate();
        ResourceRules.Held store;
        if (Monitor.IsEntered(Gate))
        {
            // a Claim's apply or restore of this thread changes a field: Gate stays held while the store lock is waited for
            var spin = new SpinWait();
            while (!ResourceRules.TryHold(out store))
            {
                if (Volatile.Read(ref _storeHoldersAtGate) > 0) return new Locked(false, default);
                spin.SpinOnce();
            }
            Monitor.Enter(Gate);
            return new Locked(true, store);
        }
        if (ResourceRules.HeldHere())
        {
            // kiln.content's code holds the store lock on this thread (a pack section's): it stays held while Gate is waited for
            store = ResourceRules.Hold();
            try { EnterGate(); }
            catch
            {
                store.Dispose();
                throw;
            }
            return new Locked(true, store);
        }
        while (true)
        {
            store = ResourceRules.Hold();
            if (Monitor.TryEnter(Gate)) return new Locked(true, store);
            store.Dispose();
            Monitor.Enter(Gate);
            if (ResourceRules.TryHold(out store)) return new Locked(true, store);
            Monitor.Exit(Gate);
        }
    }

    private const string FieldsRefused =
        "another thread runs kiln.content's code (a data pack's section) under its store lock and waits for Overrides, which this " +
        "thread holds while an Overrides.Claim's apply or restore runs; nothing was changed (change the field outside the apply or restore)";

    // The fields a refused give-back leaves as they are ("stack of Test::Item <guid>, ..."): the claims of who (all, or on one
    // resource), or, for Rebase, every claim on a resource a mod registered again. Empty: nothing would have changed. A refusal comes
    // only while this thread holds Gate (EnterFields), so Resources is read safely here.
    private static string FieldsLeft(Func<ResourceId, ResourceState, FieldClaim, bool> which) =>
        string.Join(", ", Resources.SelectMany(r => r.Value.Claims.Where(c => which(r.Key, r.Value, c))
            .Select(c => $"{c.Path} of {r.Key.Describe(r.Value.Type)}")));

    private static string NotGivenBack(string fields) => $"{fields} {(fields.Contains(", ") ? "were" : "was")} not given back: {FieldsRefused}";

    private sealed record Holder(string Mod, ModContext? Context);
    private sealed record GenericClaim(Holder Holder, string Target, Action Restore, long Seq);
    private sealed record FieldClaim(Holder Holder, string Path, int Offset, int Size, byte[] Bytes, string Value, long Seq);

    private sealed class ResourceState(byte[] original, GameType type)
    {
        public byte[] Original = original;   // what the game served before the first claim; of a resource a mod made, what that mod registered last (Rebase)
        public readonly GameType Type = type;
        public readonly List<FieldClaim> Claims = [];
        public int Own = original.Length;    // how much of Original is the resource's own; lists a rule moved out of it follow (ResourceCopy)
        // kiln.content composes it with its data rules (ResourceRules): Original is the bytes without rules, and the claims are
        // put through it. False: the earlier path, Original as the game served it with every list in it (ResourceCopy).
        public bool Composed;
        // What a mod is shown as the original (ReflectedResource.Original, the "(was X)" of a change) while Composed: what the game
        // served at the first claim, the data rules' values of that moment in, as before kiln.content composed (ResourceCopy; the
        // bytes as served when a list can't be copied). Null: Original, which is those bytes.
        public byte[]? Shown;
    }

    // Who a change belongs to: the mod running on this thread, else the mod that made the handle (a ReflectedResource keeps
    // it), else the mod whose code calls (Events.TryOwner), else Kiln itself, but the last two only on the tick thread: a change
    // from a background thread through no handle of a mod's is refused, as before 1.0 (apply and restore are tick code). False:
    // a late call (logged once; the member changes nothing). The retired instance on the thread passes, for RequireLive's throw;
    // what it gives back is given back, as before 1.0 (its own claims, a moment before Kiln does it).
    private static bool TryWho(string what, Assembly? calling, ModContext? captured, Delegate? code, [NotNullWhen(true)] out Holder? who)
    {
        who = null;
        ModContext? mod;
        if (ModContext.CurrentMod is null && captured is not null)
        {
            if (ModContext.LateCall(what, calling is null ? null : ModContext.OwnerOfAssembly(calling)) ||
                ModContext.LateCall(what, captured)) return false;
            mod = captured;
        }
        else
        {
            if (!Events.TryOwner(what, calling, code, out mod)) return false;
            if (ModContext.CurrentMod is null)
            {
                // a check of its own: ApiScan reads this form, and with it the analyzer warns of these calls off the tick (KilnApis.g.cs)
                if (!Backend.Current.IsTickThread)
                    throw new InvalidOperationException(
                        $"{what}: no mod is running on this thread (a background thread), so the change could not be given back when " +
                        "the mod unloads. Make the change from your mod's code on the tick thread (Scheduler.Post), or through a " +
                        "ReflectedResource your mod got on the tick thread.");
            }
        }
        who = mod is null ? new Holder("kiln", null) : new Holder(mod.Info.Id, mod);
        return true;
    }

    // What a late change gets. LogOnly: the indexer does not throw for it.
    private static OverrideResult Late(string what) => new(OverrideStatus.Unavailable, $"{what} was not changed: the calling mod has unloaded") { LogOnly = true };

    private static void Say(Holder who, LogLevel level, string text)
    {
        if (who.Context is { } mod) mod.Log.Write(level, text);
        else Backend.Current.Log(0, level, text);
    }

    // A mod's claims are given back when it unloads; hooked once, under Gate. False: it unloaded since the caller was read (a call
    // off the tick), so nothing may be kept for it: a late call by now, logged.
    private static bool Hook(string api, Holder who)
    {
        if (who.Context is not { } mod || Hooked.Contains(mod)) return true;
        if (!mod.TryOnRetiring(() =>
            {
                using (EnterGate()) Hooked.Remove(mod);
                ReleaseHeldBy(who, unloading: true);
            }))
        {
            ModContext.LateCall(api, mod);
            return false;
        }
        Hooked.Add(mod);
        return true;
    }

    // ---- claims of any kind ---------------------------------------------------------------------------------------

    /// <summary>
    /// Claims <paramref name="target"/> (any name that is the same for everyone who wants that thing, such as
    /// <c>"mymod:max-players"</c> or <c>"setting:pvp"</c>), runs <paramref name="apply"/> and remembers
    /// <paramref name="restore"/>. When another mod holds the target the result is <see cref="OverrideStatus.Conflict"/> and
    /// <paramref name="apply"/> does not run. Claiming a target you hold runs <paramref name="apply"/> again and keeps the
    /// first <paramref name="restore"/> (it knows the original). If <paramref name="apply"/> throws, the claim is dropped and
    /// <paramref name="restore"/> is not called, so make <paramref name="apply"/> all or nothing.
    /// A field change made in <paramref name="apply"/> or <paramref name="restore"/> (<see cref="ReflectedResource.Set"/>,
    /// <see cref="ReflectedResource.Restore(string)"/>, <see cref="ReflectedResource.RestoreAll"/>, <see cref="RestoreAll"/>) is
    /// refused while kiln.content runs a data pack's section on another thread that waits for <see cref="Overrides"/>: the two
    /// would wait for each other for ever. It answers <see cref="OverrideStatus.Unavailable"/> (a give-back: false or 0), changes
    /// nothing, and logs one warning that names the resource, the field and the reason. Since 1.0.
    /// </summary>
    /// <param name="target">What is claimed.</param>
    /// <param name="apply">Makes the change.</param>
    /// <param name="restore">Undoes it. Runs when <see cref="Release"/> or <see cref="RestoreAll"/> is called, or when the mod unloads (on the thread that unloads it).</param>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that claims
    public static OverrideResult Claim(string target, Action apply, Action restore)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(apply);
        ArgumentNullException.ThrowIfNull(restore);
        const string api = "Overrides.Claim";
        if (!TryWho(api, ModContext.CurrentMod is null ? Assembly.GetCallingAssembly() : null, null, restore, out var who)) return Late($"'{target}'");
        var again = false;
        OverrideResult? refused = null;
        using (EnterGate())
        {
            if (!RequireLive(api, who)) return Late($"'{target}'");
            if (Generic.TryGetValue(target, out var held))
            {
                if (held.Holder != who) refused = Conflict(who, held.Holder.Mod, $"'{target}'", "");
                else again = true;
            }
            else
            {
                if (!Hook(api, who)) return Late($"'{target}'");
                Generic[target] = new GenericClaim(who, target, restore, ++_seq);
                PublishGeneric(target);
            }
            if (refused != null)
            {
                Say(who, LogLevel.Warn, "overrides: " + refused.Message);
                return refused;
            }
            // Keep the claim and its effect in one operation: release/unload must not restore before apply finishes.
            try
            {
                apply();
            }
            catch
            {
                if (!again)
                {
                    Generic.Remove(target);
                    PublishGeneric(target);
                }
                throw;
            }
            Say(who, LogLevel.Debug, $"overrides: {who.Mod} {(again ? "updated" : "claimed")} '{target}'");
            return new OverrideResult(OverrideStatus.Applied, $"'{target}' is {(again ? "updated" : "claimed")}");
        }
    }

    /// <summary>Gives back this mod's claim on <paramref name="target"/> (runs its restore). False when this mod does not hold it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that gives it back
    public static bool Release(string target)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        if (!TryWho("Overrides.Release", ModContext.CurrentMod is null ? Assembly.GetCallingAssembly() : null, null, null, out var who)) return false;
        GenericClaim? claim;
        using (EnterGate())
        {
            if (!Generic.TryGetValue(target, out claim) || claim.Holder != who) return false;
            Generic.Remove(target);
            PublishGeneric(target);
            RestoreGeneric(claim);
            return true;
        }
    }

    /// <summary>Gives back every claim this mod holds, newest first: resource fields get what the game had, and each
    /// <see cref="Claim"/>'s restore runs. Returns how many claims were given back. The unload does this by itself. Inside a
    /// <see cref="Claim"/>'s apply or restore the fields can stay, as <see cref="Claim"/> says (logged).</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that gives them back
    public static int RestoreAll() =>
        TryWho("Overrides.RestoreAll", ModContext.CurrentMod is null ? Assembly.GetCallingAssembly() : null, null, null, out var who)
            ? ReleaseHeldBy(who, unloading: false) : 0;

    /// <summary>The id of the mod that holds <paramref name="target"/> (a <see cref="Claim"/> name), or null.</summary>
    public static string? HolderOf(string target) =>
        Volatile.Read(ref _view).Generic.TryGetValue(target, out var c) ? c.Holder.Mod : null;

    /// <summary>Every claim in force, by every mod, oldest first.</summary>
    public static IReadOnlyList<OverrideInfo> Active
    {
        get
        {
            var view = Volatile.Read(ref _view);
            var all = new List<(long Seq, OverrideInfo Info)>();
            foreach (var c in view.Generic.Values) all.Add((c.Seq, new OverrideInfo(c.Holder.Mod, c.Target, "")));
            foreach (var (id, st) in view.Resources)
                foreach (var c in st.Claims) all.Add((c.Seq, new OverrideInfo(c.Holder.Mod, id.Describe(st.Type), $"{c.Path} = {c.Value}")));
            return all.OrderBy(x => x.Seq).Select(x => x.Info).ToList();
        }
    }

    private static int ReleaseHeldBy(Holder who, bool unloading)
    {
        var generics = new List<GenericClaim>();
        var fields = 0;
        var problems = new List<string>();
        bool holdsFields;
        using (EnterGate()) holdsFields = Resources.Values.Any(st => st.Claims.Any(c => c.Holder == who));
        // its fields first, with kiln.content's store lock (EnterFields); then its other claims, under Gate alone: their restore
        // code is the mod's and runs without the store lock
        if (holdsFields)
            using (var locks = EnterFields())
                if (locks.Refused) problems.Add(NotGivenBack(FieldsLeft((_, _, c) => c.Holder == who)));
                else
                {
                    var changed = new List<ResourceId>();
                    foreach (var (id, st) in Resources.ToList())
                    {
                        var n = st.Claims.RemoveAll(c => c.Holder == who);
                        if (n == 0) continue;
                        fields += n;
                        changed.Add(id);
                        try
                        {
                            if (Recompose(id, st) is { } problem && problem != NotServed) problems.Add($"{id.Describe(st.Type)}: {problem}");
                        }
                        catch (Exception e)
                        {
                            // one resource that cannot be put back must not keep the others (or, at unload, other services) from theirs
                            problems.Add($"{id.Describe(st.Type)}: putting it back failed: {e.Message}");
                        }
                        if (st.Claims.Count == 0) Resources.Remove(id);
                    }
                    PublishFields(CollectionsMarshal.AsSpan(changed));
                }
        using (EnterGate())
        {
            foreach (var c in Generic.Values.Where(c => c.Holder == who).ToList())
            {
                Generic.Remove(c.Target);
                PublishGeneric(c.Target);
                generics.Add(c);
            }
            foreach (var c in generics.OrderByDescending(c => c.Seq)) RestoreGeneric(c);
        }
        var count = fields + generics.Count;
        if (count > 0) Say(who, LogLevel.Info, $"overrides: gave back {count} change{(count == 1 ? "" : "s")} of {who.Mod}{(unloading ? " (unloading)" : "")}");
        foreach (var p in problems) Say(who, LogLevel.Warn, "overrides: " + p);
        return count;
    }

    // The retired instance's own call throws, as before 1.0. False: the mod unloaded since the caller was read (a call off the
    // tick through a handle): a late call by now, logged.
    private static bool RequireLive(string api, Holder who)
    {
        if (who.Context is not { Alive: false } mod) return true;
        if (ModContext.RunsHere(mod)) throw new InvalidOperationException("the mod is unloading");
        ModContext.LateCall(api, mod);
        return false;
    }

    // A restore belongs to its original owner, including during unload. It cannot create ownerless replacement claims.
    private static void RestoreGeneric(GenericClaim claim)
    {
        var previous = ModAttribution.Capture();
        previous.SwitchTo(claim.Holder.Context);
        try { claim.Restore(); }
        catch (Exception e) { Say(claim.Holder, LogLevel.Error, $"overrides: restoring '{claim.Target}' failed: {e.Message}"); }
        finally { previous.Restore(); }
    }

    // ---- fields of resources --------------------------------------------------------------------------------------

    private sealed record NativeOwner(ulong Value);
    private static readonly ConditionalWeakTable<IKilnBackend, NativeOwner> Owners = new();

    // One native owner for every composed resource: the layers of all mods are put together here, so no mod's override
    // hides another's. (A put per mod would each hold the whole resource, and the last put would win every field.)
    private static ulong SharedOwner => Owners.GetValue(Backend.Current, b => new NativeOwner(b.OwnerCreate("kiln.overrides"))).Value;

    private static bool Overlaps(FieldClaim c, int offset, int size) => c.Offset < offset + size && offset < c.Offset + c.Size;

    private const string NotServed = "the game does not have it, and no loaded mod registers it now";

    // Puts the resource together from the original bytes and every claim, oldest claim first; no claims: the game's own again.
    // Null when it worked, else what went wrong. Under Gate.
    private static string? Recompose(ResourceId id, ResourceState st) => Recompose(id, st, out _);

    // unchanged: kiln.content refused or could not compose, and changed nothing (what was served before the call still is).
    private static string? Recompose(ResourceId id, ResourceState st, out bool unchanged)
    {
        unchanged = false;
        var owner = SharedOwner;
        if (st.Composed)
        {
            if (st.Claims.Count == 0)
            {
                ResourceRules.Remove(owner, id, forget: false);   // rules on kiln.content's copy stay until the world ends
                return null;
            }
            var edits = st.Claims.OrderBy(c => c.Seq).Select(c => (c.Seq, c.Offset, c.Bytes)).ToList();
            var outcome = ResourceRules.Put(owner, id, st.Original, edits, out var why);
            unchanged = outcome is ResourceRules.Outcome.Refused or ResourceRules.Outcome.Unavailable;
            return outcome switch
            {
                ResourceRules.Outcome.Ok => null,
                ResourceRules.Outcome.NotFound => NotServed,
                _ => why.Length > 0 ? why : "kiln.content did not take the change",
            };
        }
        if (st.Claims.Count == 0)
        {
            ResourceStore.Remove(owner, id);
            return null;
        }
        var bytes = (byte[])st.Original.Clone();
        foreach (var c in st.Claims.OrderBy(c => c.Seq)) Buffer.BlockCopy(c.Bytes, 0, bytes, c.Offset, c.Size);
        var rc = ResourceStore.Put(owner, id, bytes);
        if (rc != 0) return $"kiln.assets did not take the resource (error {rc})";
        var served = ResourceStore.Read(id);
        return served == null ? NotServed : served.AsSpan().SequenceEqual(bytes) ? null
            : "the game does not get the changed bytes: the resource is not one of the game's own, or another override of it takes precedence";
    }

    private static OverrideResult Conflict(Holder who, string holder, string what, string detail) =>
        new(OverrideStatus.Conflict,
            $"refused: {what} is already changed by mod '{holder}'{detail}; mod '{who.Mod}' asked for it too. The first change keeps it until that mod restores it or unloads.",
            holder);

    private static string Show(GameType t, ReadOnlySpan<byte> bytes) =>
        GameValueCodec.IsScalar(t.Kind)
            ? GameValueCodec.Format(GameValueCodec.Read(bytes, t.Kind, t.Size, t.EnumValues), t.Kind, t.EnumValues)
            : new Guid(bytes).ToString();

    private const string SetApi = "ReflectedResource.Set";

    // A caller-supplied value that is not one of the types ResourceLayout.Encode accepts: formatted once before any lock,
    // so mod ToString/IFormattable code never runs under kiln.content's store lock or Overrides.Gate, while preserving
    // the exact refusal text (and never letting a custom ToString value pass as a string/number/GUID).
    private sealed class RefusedValue
    {
        private readonly string? _text;
        private readonly ExceptionDispatchInfo? _error;

        public RefusedValue(string text) => _text = text;
        public RefusedValue(Exception error) => _error = ExceptionDispatchInfo.Capture(error);

        public override string ToString()
        {
            _error?.Throw();
            return _text ?? "";
        }
    }

    private static object? SnapshotValue(object? value)
    {
        switch (value)
        {
            case null:
            case bool:
            case sbyte or byte or short or ushort or int or uint or long or ulong:
            case float or double or decimal or char:
            case string or Guid or Enum:
                return value;
            case byte[] raw:
                return raw.Length == 16 ? (byte[])raw.Clone() : raw;
            default:
                try { return new RefusedValue($"{value}"); }
                catch (Exception e) { return new RefusedValue(e); }
        }
    }

    // calling: the assembly of the code that called the handle, where no mod runs on the thread (SetField, RestoreField,
    // RestoreResource); null: not known.
    internal static OverrideResult SetField(ResourceId id, GameType type, string path, object? value, ModContext? captured = null, Assembly? calling = null)
    {
        if (!ResourceStore.Available || SharedOwner == 0)
            return new(OverrideStatus.Unavailable, "kiln.assets is not running here: nothing was changed");
        if (!TryWho(SetApi, calling, captured, null, out var who)) return Late($"{path} of {id.Describe(type)}");
        value = SnapshotValue(value);
        OverrideResult result;
        using (var locks = EnterFields())                              // kiln.content's store lock and Gate
            result = locks.Refused
                ? new(OverrideStatus.Unavailable, $"{path} of {id.Describe(type)} was not changed for mod '{who.Mod}': {FieldsRefused}")
                : SetFieldLocked(who, id, type, path, value);
        if (result.Ok && ResourceStore.IsNew(id)) FollowReloads();
        Say(who, result.Ok ? LogLevel.Debug : LogLevel.Warn, "overrides: " + result.Message);
        return result;
    }

    private static OverrideResult SetFieldLocked(Holder who, ResourceId id, GameType type, string path, object? value)
    {
        if (!RequireLive(SetApi, who) || !Hook(SetApi, who)) return Late($"{path} of {id.Describe(type)}");
        var what = $"{path} of {id.Describe(type)}";
        Resources.TryGetValue(id, out var existing);
        byte[]? original;
        var own = existing?.Own ?? 0;
        var composed = existing?.Composed ?? false;
        var firstServed = existing?.Shown;
        try { original = existing?.Original ?? ReadOriginal(id, type, out own, out composed, out firstServed); }   // served elsewhere from now on, so with everything it refers to
        catch (ResourceCopyException e)
        {
            return new(OverrideStatus.Unavailable, $"{what} was not changed for mod '{who.Mod}': {e.Message}");
        }
        if (original == null) return new(OverrideStatus.NotFound, $"{id.Describe(type)} is not served by the game: nothing was changed");
        var spot = ResourceLayout.Locate(original.AsSpan(0, own), type, path);   // a bad path or value throws here, before anything changes; a list a rule moved out too
        var bytes = ResourceLayout.Encode(spot, value, path);
        if (existing?.Claims.FirstOrDefault(c => c.Holder != who && Overlaps(c, spot.Offset, bytes.Length)) is { } other)
            return Conflict(who, other.Holder.Mod, what, $" (set to {other.Value})");
        var state = existing ?? new ResourceState(original, type) { Own = own, Composed = composed, Shown = firstServed };
        var before = state.Claims.ToList();
        state.Claims.RemoveAll(c => c.Holder == who && Overlaps(c, spot.Offset, bytes.Length));
        string shown;
        try
        {
            shown = Show(spot.Type, bytes);
            state.Claims.Add(new FieldClaim(who, path, spot.Offset, bytes.Length, bytes, shown, ++_seq));
            if (Recompose(id, state, out var unchanged) is { } problem)
            {
                state.Claims.Clear();
                state.Claims.AddRange(before);
                if (!unchanged) Recompose(id, state);                // back to what was served before this call (a refusal changed nothing)
                if (state.Claims.Count == 0) Resources.Remove(id);
                return new(OverrideStatus.Unavailable, $"{what} was not changed for mod '{who.Mod}': {problem}") { LogOnly = problem is NotServed };
            }
            Resources[id] = state;
        }
        finally { PublishFields(id); }                               // also when it threw: the reads say what is held now
        return new(OverrideStatus.Applied, $"{what} = {shown} (was {Was(state, path, spot, bytes.Length)})");
    }

    // The field's value before any claim, as a mod is shown it ("(was X)", ReflectedResource.Original): from what the game served
    // at the first claim (Shown, while kiln.content composes), else from Original, which is that. Found again by its path: a list
    // the copy brought in may lie elsewhere in Shown.
    private static string Was(ResourceState st, string path, ResourceLayout.Spot spot, int size)
    {
        if (st.Shown is { } served)
            try
            {
                var at = ResourceLayout.Locate(served, st.Type, path);
                if (at.Offset >= 0 && at.Offset <= served.Length - size) return Show(at.Type, served.AsSpan(at.Offset, size));
            }
            catch (Exception e) when (e is ArgumentException or InvalidDataException) { }
        return Show(spot.Type, st.Original.AsSpan(spot.Offset, size));
    }

    // The bytes a resource's claims go on: with kiln.content, its bytes without data rules (the rules go on over them and follow
    // them while the world runs); else as the game serves it, with every list it refers to (ResourceCopy). Null: not served.
    // shown: with kiln.content, what the game serves now (the rules' values in), what a mod is shown as the original; else null.
    // ResourceCopyException: a list can't be read (the message names it).
    private static byte[]? ReadOriginal(ResourceId id, GameType type, out int own, out bool composed, out byte[]? shown)
    {
        composed = false;
        shown = null;
        switch (ResourceRules.Read(id, out var bytes, out var why))
        {
            case ResourceRules.Outcome.Ok when bytes != null:
                own = bytes.Length;
                composed = true;
                shown = ServedNow(id, type);
                return bytes;
            case ResourceRules.Outcome.NotFound:
                own = 0;
                return null;
            case ResourceRules.Outcome.Refused:
            case ResourceRules.Outcome.Failed:
                throw new ResourceCopyException(why.Length > 0 ? why : "kiln.content could not read it");
        }
        return ResourceCopy.Read(id, type, out own);
    }

    // What the game serves now, with the data rules' values and every list it refers to (what Original was before kiln.content
    // composed); the bytes as served when a list can't be copied (a read through it then throws, as on a resource nobody changed).
    private static byte[]? ServedNow(ResourceId id, GameType type)
    {
        try { return ResourceCopy.Read(id, type, out _); }
        catch (ResourceCopyException) { return ResourceStore.Read(id); }
    }

    private static bool _followsReloads;

    // The mod that made a resource can be loaded again, with other bytes, while other mods hold fields of it: by a reload, or, a
    // client's server-side mod, with the next hosted world (not on a dedicated server: no mod is loaded again there, and Rebase puts
    // the claims above the overrides made after them). Subscribed once, with the first claim on such a resource, as Kiln's own
    // handlers.
    private static void FollowReloads()
    {
        using (EnterGate())
        {
            if (_followsReloads) return;
            _followsReloads = true;
        }
        var previous = ModAttribution.Capture();
        previous.SwitchTo(null);
        try
        {
            Events.OnBeforeMods<ModReloadedEvent>(static _ => Rebase());
            Events.OnBeforeMods<ServerStartingEvent>(static _ =>
            {
                if (Mods.Side == ModSide.Client && Mods.All.Any(m => m.IsLoaded && m.Side == ModSide.Server)) Rebase();
            });
        }
        finally { previous.Restore(); }
    }

    // Puts the claims on resources mods made onto the bytes those mods register now. A field is found again by its path; a claim
    // whose field is gone is given back.
    private static void Rebase()
    {
        var gone = new List<(Holder Who, string Text)>();
        using (var locks = EnterFields())                              // kiln.content's store lock and Gate
        {
            if (locks.Refused)
            {
                if (FieldsLeft((r, _, _) => ResourceStore.IsNew(r)) is { Length: > 0 } left)
                    Backend.Current.Log(0, LogLevel.Warn,
                        $"overrides: {left} {(left.Contains(", ") ? "stay" : "stays")} on the bytes from before the resource was registered again: {FieldsRefused}");
                return;
            }
            var made = Resources.Where(r => ResourceStore.IsNew(r.Key)).ToList();
            try
            {
                foreach (var (id, st) in made)
                {
                    if (st.Composed) ResourceRules.Remove(SharedOwner, id, forget: true);
                    else ResourceStore.Remove(SharedOwner, id);              // now a read gives what is registered
                    byte[]? now = null;
                    var own = 0;
                    try
                    {
                        now = ReadOriginal(id, st.Type, out own, out var composed, out var shown);
                        if (now != null) (st.Composed, st.Shown) = (composed, shown);   // what it registers now, as Original was before
                    }
                    catch (ResourceCopyException e) { gone.Add((st.Claims[^1].Holder, $"{id.Describe(st.Type)}: the changes stay on the bytes from before: {e.Message}")); }
                    if (now != null && !now.AsSpan().SequenceEqual(st.Original))
                    {
                        st.Original = now;
                        st.Own = own;
                        for (var i = st.Claims.Count - 1; i >= 0; i--)
                        {
                            var claim = st.Claims[i];
                            var why = "the resource was registered again without this field";
                            try
                            {
                                var spot = ResourceLayout.Locate(now.AsSpan(0, own), st.Type, claim.Path);
                                if (spot.Type.Size == claim.Size)
                                {
                                    st.Claims[i] = claim with { Offset = spot.Offset };
                                    continue;
                                }
                            }
                            catch (ArgumentException) { }
                            catch (InvalidDataException e) { why = $"in the bytes registered now, {e.Message} (as a list a data rule made longer does)"; }
                            st.Claims.RemoveAt(i);
                            gone.Add((claim.Holder, $"{claim.Path} of {id.Describe(st.Type)}: {why}, so the change by mod '{claim.Holder.Mod}' is given back"));
                        }
                    }
                    if (st.Claims.Count == 0) Resources.Remove(id);
                    else if (Recompose(id, st) is { } problem && problem != NotServed) gone.Add((st.Claims[^1].Holder, $"{id.Describe(st.Type)}: {problem}"));
                }
            }
            finally { PublishFields(made.Select(r => r.Key).ToArray()); }
        }
        foreach (var (who, text) in gone) Say(who, LogLevel.Warn, "overrides: " + text);
    }

    internal static bool RestoreField(ResourceId id, GameType type, string path, ModContext? captured = null, Assembly? calling = null)
    {
        if (!TryWho("ReflectedResource.Restore", calling, captured, null, out var who)) return false;
        var removed = 0;
        string? warn = null;
        using (var locks = EnterFields())                              // kiln.content's store lock and Gate
        {
            if (!Resources.TryGetValue(id, out var st)) return false;
            var spot = ResourceLayout.Locate(st.Original, type, path);
            if (locks.Refused)
            {
                if (st.Claims.Any(c => c.Holder == who && Overlaps(c, spot.Offset, spot.Type.Size)))
                    warn = "overrides: " + NotGivenBack($"{path} of {id.Describe(type)}");
            }
            else
            {
                removed = st.Claims.RemoveAll(c => c.Holder == who && Overlaps(c, spot.Offset, spot.Type.Size));
                if (removed != 0)
                    try
                    {
                        if (Recompose(id, st) is { } problem && problem != NotServed) warn = $"overrides: {path} of {id.Describe(type)}: {problem}";
                        if (st.Claims.Count == 0) Resources.Remove(id);
                    }
                    finally { PublishFields(id); }
            }
        }
        if (warn != null) Say(who, LogLevel.Warn, warn);
        if (removed == 0) return false;
        Say(who, LogLevel.Debug, $"overrides: {who.Mod} gave back {path} of {id.Describe(type)}");
        return true;
    }

    internal static int RestoreResource(ResourceId id, ModContext? captured = null, Assembly? calling = null)
    {
        if (!TryWho("ReflectedResource.RestoreAll", calling, captured, null, out var who)) return 0;
        var removed = 0;
        string? warn = null;
        using (var locks = EnterFields())                              // kiln.content's store lock and Gate
        {
            if (locks.Refused)
            {
                if (FieldsLeft((r, _, c) => r == id && c.Holder == who) is { Length: > 0 } left) warn = "overrides: " + NotGivenBack(left);
            }
            else if (Resources.TryGetValue(id, out var st))
            {
                removed = st.Claims.RemoveAll(c => c.Holder == who);
                if (removed != 0)
                    try
                    {
                        if (Recompose(id, st) is { } problem && problem != NotServed) warn = $"overrides: {id.Describe(st.Type)}: {problem}";
                        if (st.Claims.Count == 0) Resources.Remove(id);
                    }
                    finally { PublishFields(id); }
            }
        }
        if (warn != null) Say(who, LogLevel.Warn, warn);
        if (removed == 0) return 0;
        Say(who, LogLevel.Debug, $"overrides: {who.Mod} gave back {removed} field(s) of {id.Describe(null)}");
        return removed;
    }

    internal static string? FieldHolder(ResourceId id, GameType type, string path)
    {
        if (!Volatile.Read(ref _view).Resources.TryGetValue(id, out var st)) return null;
        var spot = ResourceLayout.Locate(st.Original, type, path);
        return st.Claims.FirstOrDefault(c => Overlaps(c, spot.Offset, spot.Type.Size))?.Holder.Mod;
    }

    /// <summary>What the game served before the first claim on the resource (the data rules' values of that moment in), or null
    /// when nobody holds a field of it.</summary>
    internal static byte[]? OriginalBytes(ResourceId id) =>
        Volatile.Read(ref _view).Resources.TryGetValue(id, out var st) ? st.Shown ?? st.Original : null;

    /// <summary>Drops every claim (tests).</summary>
    internal static void ResetForTests()
    {
        using (EnterGate())
        {
            Generic.Clear();
            Resources.Clear();
            Hooked.Clear();
            _followsReloads = false;
            Volatile.Write(ref _view, NoClaims);
        }
    }
}
