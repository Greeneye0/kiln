// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>Jump choices, NOT <see cref="PlayerStateId"/> values. Since 0.2.0-dev.32.2.
/// Since 0.2.0-dev.32.15 these stable Kiln ids are translated by name to the running game's keen::actor::JumpType.</summary>
// kiln-game-value: not a game value: stable public Kiln ids; JumpTypes resolves both directions by name, never by these numbers
public enum JumpType : byte
{
    /// <summary>No jump type; the game's water branch can select it instead of a submerged jump.</summary>
    Invalid = 0,
    /// <summary>The ordinary jump from level ground.</summary>
    Default = 1,
    /// <summary>The second, mid-air jump after an ordinary jump (double jump).</summary>
    DoubleDefault = 2,
    /// <summary>The second, mid-air jump when the player was sprinting.</summary>
    DoubleSprint = 3,
    /// <summary>The second, mid-air jump after a <see cref="Mountain"/> jump; the game gives it the same shorter height.</summary>
    DoubleMountain = 4,
    /// <summary>The running jump after at least half a second of sprinting.</summary>
    Sprint = 5,
    /// <summary>The ordinary jump while submerged in water.</summary>
    DefaultSubmerged = 6,
    /// <summary>The struggling jump while submerged in water.</summary>
    StruggleSubmerged = 7,
    /// <summary>The game's jump type for the glider.</summary>
    Glider = 8,
    /// <summary>The jump that enters a grappling-hook swing.</summary>
    HookSwingEnter = 9,
    /// <summary>The jump that leaves a grappling-hook swing.</summary>
    HookSwingDefaultExit = 10,
    /// <summary>The jump that leaves a grappling-hook swing when a sprint jump is eligible.</summary>
    HookSwingSprintExit = 11,
    /// <summary>A jump off a ladder while climbing it.</summary>
    LadderClimbing = 12,
    /// <summary>A jump off a wall while free climbing.</summary>
    FreeClimbing = 13,
    /// <summary>The shorter jump from steep ground (slope above 45° but below the sliding angle).</summary>
    Mountain = 14,
    /// <summary>The jump from ground steep enough to slide on.</summary>
    Slide = 15,
    /// <summary>The game's jump type for a jumping attack.</summary>
    Attack = 16,
    /// <summary>The game's jump type for its Airwolf movement (the <c>AirwolfActive</c> locomotion flag).</summary>
    Airwolf = 17,
    /// <summary>The game's jump type for NPC movement.</summary>
    NpcMovement = 18,
    /// <summary>A launch from a jump pad.</summary>
    JumpPad = 19,
}

/// <summary>The world making a jump choice; a host runs both. Since 0.2.0-dev.32.2.</summary>
public enum JumpWorld : byte
{
    /// <summary>The authoritative server world (dedicated server or local host).</summary>
    Server = 0,
    /// <summary>The game client's prediction storage; the choice can run again during replay.</summary>
    Prediction = 1,
}

/// <summary>A copied jump candidate, valid for the synchronous handler: only <see cref="Chosen"/> is writable.
/// This is a choice, not permission; the game's costs, validation and fallback still apply. Since 0.2.0-dev.32.2.</summary>
public struct JumpSelection
{
    private JumpType _chosen;
    internal JumpSelection(EntityId entity, JumpWorld world, JumpType original, JumpType chosen)
    {
        Entity = entity;
        World = world;
        Original = original;
        _chosen = chosen;
    }

    /// <summary>The current player entity; None when the engine reports none.</summary>
    public EntityId Entity { get; }
    /// <summary>Authority or client prediction, not the process side.</summary>
    public JumpWorld World { get; }
    /// <summary>The game's original candidate (the same for every handler).</summary>
    public JumpType Original { get; }
    /// <summary>The previous handler's accepted choice; set to any defined <see cref="JumpType"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="JumpType"/>.</exception>
    public JumpType Chosen
    {
        get => _chosen;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value), value, "JumpType must be a defined Kiln jump choice");
            _chosen = value;
        }
    }
}

/// <summary>A synchronous game-job-thread handler, in both server and prediction worlds (both on a host). Be fast,
/// deterministic and replay-safe: no blocking, awaiting, tick-thread APIs or persistent side effects. Since 0.2.0-dev.32.2.</summary>
public delegate void JumpSelectingHandler(ref JumpSelection jump);

public static unsafe partial class Players
{
    /// <summary>Changes a candidate jump type before the caller consumes it. Runs synchronously on the game's job
    /// thread in the server world AND client prediction; a host runs both, and prediction may replay the choice.
    /// Handlers must be fast, deterministic and replay-safe: no blocking, awaiting, tick-thread APIs or retained call
    /// state. The mod must run on server AND clients (<c>side: both</c>, same version/configuration).
    /// This changes the candidate, not permission: game costs, validation and fallback still apply. Handlers run in
    /// registration order; an exception keeps the value from before that handler and is logged once per mod.
    /// Dispose to unlisten; the subscription ends automatically when the mod unloads. Since 0.2.0-dev.32.2.</summary>
    /// <exception cref="NotSupportedException">kiln.jump is missing or its hook is not installed; the message says why.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    [AnyThread]
    [RequiresCapability(PlayersCaps.JumpSelection)]
    public static IDisposable OnJumpSelecting(JumpSelectingHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return JumpDispatch.Add(handler);
    }
}

internal static unsafe class JumpNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Choice
    {
        public uint Size, Entity;
        public byte World, Original, Chosen, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Status
    {
        public uint Size;
        public byte Available, Installed;
        public ushort Reserved;
        public uint Listeners;
        public ulong Calls, Changed, Refused, Faults;
        public fixed byte Reason[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<Choice*, void*, void>, void*, ulong*, int> Listen;
        public delegate* unmanaged[Cdecl]<ulong, int> Unlisten;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    internal static (bool Installed, CapabilityReason Cause, string Reason) Availability(out Table* table)
    {
        table = Services.Get<Table>("kiln.jump", 1);
        if (table == null) return (false, CapabilityReason.ServiceMissing, "kiln.jump is not loaded or its table is older than v1");
        if (table->Header.Version < 1 || table->Listen == null || table->Unlisten == null || table->GetStatus == null)
            return (false, CapabilityReason.ServiceOlder, "kiln.jump v1 table is incomplete (update Kiln)");
        Status status = default;
        status.Size = (uint)sizeof(Status);
        if (table->GetStatus(&status) != 0) return (false, CapabilityReason.Faulted, "kiln.jump status could not be read");
        var length = 0;
        while (length < 128 && status.Reason[length] != 0) length++;
        var reason = Encoding.UTF8.GetString(status.Reason, length);
        if (status.Installed == 0)
            return (false, CapabilityReason.SymbolMissing, reason.Length > 0 ? reason : "kiln.jump return-site hook is not installed");
        if (!JumpTypes.TryGet(out _, out reason)) return (false, CapabilityReason.SymbolMissing, reason);
        return (true, CapabilityReason.None, "");
    }

    internal static void ReportCapability()
    {
        var status = Availability(out _);
        ServiceCaps.Report(PlayersCaps.JumpSelection, status.Installed ? CapabilityState.Available : CapabilityState.Unavailable,
            status.Cause, status.Reason);
    }
}

// Static default-load-context thunk + numeric ids, like Kiln.Abilities' attachments: no native GCHandle points into a mod.
internal static unsafe class JumpDispatch
{
    private sealed class ModState
    {
        public int Closed, Inflight, Warned;
        public bool Watched;
    }
    private sealed class Entry : IDisposable
    {
        public required long Id;
        public required JumpSelectingHandler Handler;
        public required ModContext? Mod;
        public required ModState State;
        public required JumpNative.Table* Table;
        public required JumpTypes Types;
        public ulong Native;
        public int Active = 1;
        public void Dispose() => Remove(this);
    }

    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<long, Entry> Entries = new();
    private static readonly ConditionalWeakTable<ModContext, ModState> States = new();
    private static readonly ModState NoMod = new();
    private static long _ids;
    [ThreadStatic] private static int _inside;

    internal static IDisposable Add(JumpSelectingHandler handler)
    {
        var status = JumpNative.Availability(out var table);
        JumpNative.ReportCapability();
        if (!status.Installed) throw new NotSupportedException($"Players.OnJumpSelecting: {status.Reason}");
        if (!JumpTypes.TryGet(out var types, out var why)) throw new NotSupportedException($"Players.OnJumpSelecting: {why}");
        var mod = ModContext.CurrentMod ?? ModContext.OwnerOf(handler);
        var state = mod is null ? NoMod : States.GetValue(mod, _ => new ModState());
        lock (Gate)
        {
            if (mod is not null && !state.Watched)
            {
                if (!mod.TryOnRetiring(() => Retire(mod, state)))
                    throw new InvalidOperationException("Players.OnJumpSelecting: the calling mod is unloading");
                state.Watched = true;
                mod.UnloadStarting += () => Close(state);
            }
            // Watch before checking admission: BeginUnload may otherwise finish its snapshot before we subscribe.
            // If it raced the subscriptions, reject here before publishing any callback into the mod.
            if (mod is { Alive: false } or { Unloading: true } || Volatile.Read(ref state.Closed) != 0)
                throw new InvalidOperationException("Players.OnJumpSelecting: the calling mod is unloading");
            var entry = new Entry { Id = Interlocked.Increment(ref _ids), Handler = handler, Mod = mod, State = state, Table = table, Types = types! };
            Entries[entry.Id] = entry;
            ulong handle = 0;
            var rc = table->Listen(mod?.Owner ?? 0, &Dispatch, (void*)entry.Id, &handle);
            entry.Native = handle;
            if (rc != 0 || handle == 0 || Volatile.Read(ref state.Closed) != 0)
            {
                Remove(entry);
                if (rc == 3) throw new NotSupportedException($"Players.OnJumpSelecting: {JumpNative.Availability(out _).Reason}");
                throw new InvalidOperationException($"Players.OnJumpSelecting: kiln.jump refused the listener ({rc}), or its mod is unloading");
            }
            return entry;
        }
    }

    private static void Remove(Entry entry)
    {
        lock (Gate)
        {
            if (Interlocked.Exchange(ref entry.Active, 0) == 0) return;
            Entries.TryRemove(entry.Id, out _);
            if (entry.Native != 0) entry.Table->Unlisten(entry.Native);
            entry.Native = 0;
        }
    }

    private static string? Close(ModState state)
    {
        Interlocked.Exchange(ref state.Closed, 1);
        // Match native wraps' bounded admission wait; never wait on our own handler. The host defers OnUnload while busy.
        var timer = Stopwatch.StartNew();
        while (_inside == 0 && Volatile.Read(ref state.Inflight) != 0 && timer.ElapsedMilliseconds < 2) Thread.Yield();
        var inside = Volatile.Read(ref state.Inflight);
        return inside == 0 ? null : $"{inside} call(s) still inside kiln.jump handlers";
    }

    private static void Retire(ModContext mod, ModState state)
    {
        Interlocked.Exchange(ref state.Closed, 1);
        lock (Gate)
            foreach (var entry in Entries.Values)
                if (ReferenceEquals(entry.Mod, mod)) Remove(entry);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Dispatch(JumpNative.Choice* native, void* user)
    {
        var outer = ModAttribution.Capture();
        try
        {
            if (native == null || native->Size < sizeof(JumpNative.Choice) || native->World > 1 ||
                !Entries.TryGetValue((long)user, out var entry)) return;
            Interlocked.Increment(ref entry.State.Inflight);
            try
            {
                if (Volatile.Read(ref entry.Active) == 0 || Volatile.Read(ref entry.State.Closed) != 0 || entry.Mod is { Alive: false }) return;
                if (!entry.Types.TryPublic(native->Original, out var original) || !entry.Types.TryPublic(native->Chosen, out var chosen)) return;
                using var admission = ModAttribution.Admit(entry.Mod);
                if (admission.Refused) return;
                outer.SwitchTo(entry.Mod);
                _inside++;
                try
                {
                    var jump = new JumpSelection(new EntityId(native->Entity), (JumpWorld)native->World, original, chosen);
                    entry.Handler(ref jump);
                    native->Chosen = entry.Types.Native(jump.Chosen);  // commit only on success; an exception preserves the incoming value
                }
                catch (Exception error)
                {
                    if (Interlocked.Exchange(ref entry.State.Warned, 1) == 0)
                        Backend.Current.Log(entry.Mod?.Owner ?? 0, LogLevel.Error,
                            $"players: jump selection handler threw: {error.GetType().Name}: {error.Message}");
                }
                finally { _inside--; }
            }
            finally { Interlocked.Decrement(ref entry.State.Inflight); }
        }
        catch { /* no managed exception may cross the unmanaged callback boundary */ }
        finally { outer.Restore(); }
    }
}
