// SPDX-License-Identifier: MIT
// Managed surface for kiln.gate.functions v1: canonical game-function registry, multiplexed entry/tap hooks,
// descriptor types ready for generated bindings, and conflict inspection.
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>Process side on which a cataloged game function exists.</summary>
public enum GameFunctionSide : uint
{
    /// <summary>Dedicated server or hosting server world only.</summary>
    Server = 1,
    /// <summary>Game client only.</summary>
    Client = 2,
    /// <summary>Both server and client binaries.</summary>
    Both = 3,
}

/// <summary>Expected execution thread of a cataloged game function.</summary>
public enum GameFunctionThread : uint
{
    /// <summary>May run on any thread.</summary>
    Any = 0,
    /// <summary>Server world simulation tick thread; in a process with no server world (a joined client), the client
    /// world's thread, the tick thread mods run on there.</summary>
    ServerTick = 1,
    /// <summary>Client main / world thread.</summary>
    ClientMain = 2,
    /// <summary>Client render / graphics thread.</summary>
    Render = 3,
    /// <summary>Engine job-system worker thread.</summary>
    JobWorker = 4,
}

/// <summary>Informational stability tier of a cataloged game function. Mods may use any listed function whose modes,
/// side, thread, and capability allow it; the 1.0 compatibility promise covers only <see cref="Advanced"/>.</summary>
public enum GameFunctionStability : uint
{
    /// <summary>A scope anchor or a function nobody has tried from a mod; may change or go in any release.</summary>
    Internal = 1,
    /// <summary>Kiln's own services sit on it; its order, arguments or its entry may change in any release, and
    /// cancelling or overriding it can break the Kiln feature that uses it.</summary>
    Service = 2,
    /// <summary>Kept through 1.x like the rest of the API.</summary>
    Advanced = 3,
}

/// <summary>Allowed entry hook and direct-call modes on a cataloged game function.</summary>
[Flags]
public enum GameFunctionModes : uint
{
    /// <summary>No entry hook or direct-call modes are permitted.</summary>
    None = 0,
    /// <summary>Direct invocation through <c>kiln.gate.functions</c>.</summary>
    Call = 1u << 0,
    /// <summary>Read-only observation after the call completes.</summary>
    Observe = 1u << 1,
    /// <summary>Pre-call hook. Community functions require the <c>edit</c> mode to change arguments.</summary>
    Before = 1u << 2,
    /// <summary>Post-call hook. Built-in functions allow return edits. Community functions expose a read-only result.</summary>
    After = 1u << 3,
    /// <summary>Pre-call cancellation skipping original/override execution.</summary>
    Cancel = 1u << 4,
    /// <summary>Full override replacing or wrapping the original function.</summary>
    Override = 1u << 5,
}

/// <summary>Entry hook subscription phase on a cataloged game function.</summary>
public enum GameFunctionPhase : uint
{
    /// <summary>Read-only observation on a snapshot copy after the call completes.</summary>
    Observe = 1,
    /// <summary>Runs before the original or override; may mutate arguments or cancel when allowed.</summary>
    Before = 2,
    /// <summary>Runs after the original or override. Only built-in functions allow return edits.</summary>
    After = 3,
    /// <summary>Replaces or wraps the original call (later registration wins on conflict).</summary>
    Override = 4,
}

/// <summary>Subscription mode for a mid-function register tap.</summary>
public enum GameFunctionTapMode : uint
{
    /// <summary>Read-only snapshot of registers at the tap point.</summary>
    Observe = 1,
    /// <summary>Writable registers within the tap's declared write mask.</summary>
    Modify = 2,
}

/// <summary>Runtime resolution and hook state of a cataloged game function or tap.</summary>
public enum GameFunctionState : uint
{
    /// <summary>Symbol has not resolved on this game build.</summary>
    Unresolved = 0,
    /// <summary>Symbol resolved; no physical hook is installed yet.</summary>
    Resolved = 1,
    /// <summary>Physical trampoline is installed and multiplexing subscribers.</summary>
    Hooked = 2,
    /// <summary>Function faulted during a native call or dispatch.</summary>
    Faulted = 3,
    /// <summary>Unavailable on this process side or gated off by its capability.</summary>
    Unavailable = 4,
}

/// <summary>Runtime metadata for a built-in or community game function.
/// Call or hook a library function through <see cref="ModLibraries"/> using its imported contract key.</summary>
/// <param name="Id">Canonical Kiln function identifier (for example <c>"combat.applyDamage"</c>).</param>
/// <param name="StableId">Permanent ID from <c>ids.lock.json</c> for a built-in function. Kiln derives a community function’s ID from its provider-qualified name. Reacquire hooks after a reload.</param>
/// <param name="Symbol">Backing symbol for a built-in function. Community functions leave this empty.</param>
/// <param name="DisplayName">Human-readable name, never null or empty.</param>
/// <param name="Capability">Capability row gating this function, or empty if ungated.</param>
/// <param name="Side">Process side on which the function exists.</param>
/// <param name="Thread">Expected execution thread.</param>
/// <param name="Stability">Informational stability tier (the 1.0 promise covers only <c>Advanced</c>). This view maps community functions to <c>Advanced</c>. The registry view labels them <c>community</c>.</param>
/// <param name="Modes">Allowed entry hook and call modes.</param>
/// <param name="TapCount">Number of declared mid-function taps.</param>
/// <param name="State">Current runtime state.</param>
/// <param name="SubscriberCount">Active hook registrations. One mod can register at several stages.</param>
/// <param name="OverrideCount">Active override subscribers.</param>
/// <param name="ConflictCount">Recorded override conflict count.</param>
/// <param name="Resolved">True when the function resolved on this build.</param>
public sealed record GameFunctionInfo(
    string Id,
    uint StableId,
    string Symbol,
    string DisplayName,
    string Capability,
    GameFunctionSide Side,
    GameFunctionThread Thread,
    GameFunctionStability Stability,
    GameFunctionModes Modes,
    int TapCount,
    GameFunctionState State,
    int SubscriberCount,
    int OverrideCount,
    int ConflictCount,
    bool Resolved);

/// <summary>Runtime metadata and status of one mid-function register tap.</summary>
/// <param name="FunctionId">Stable id of the parent game function.</param>
/// <param name="TapIndex">Zero-based index of this tap within its parent function.</param>
/// <param name="Name">Tap name within the parent function.</param>
/// <param name="Symbol">Backing sigdb symbol name.</param>
/// <param name="Capability">Effective capability row gating this tap.</param>
/// <param name="Mode">Maximum mode allowed by this tap.</param>
/// <param name="Checked">True when checked hook installation is required.</param>
/// <param name="State">Current runtime state.</param>
/// <param name="SubscriberCount">Active subscribers on this tap.</param>
/// <param name="ReadMask">Bitmask of registers declared readable at this tap.</param>
/// <param name="WriteMask">Bitmask of registers declared writable at this tap.</param>
/// <param name="Resolved">True when the tap resolved on this build.</param>
public sealed record GameFunctionTapInfo(
    uint FunctionId,
    int TapIndex,
    string Name,
    string Symbol,
    string Capability,
    GameFunctionTapMode Mode,
    bool Checked,
    GameFunctionState State,
    int SubscriberCount,
    ulong ReadMask,
    ulong WriteMask,
    bool Resolved)
{
    /// <summary>The tap's readable name, made from <see cref="Name"/> (<c>"damageFinal"</c> reads "Damage Final"); never
    /// null or empty.</summary>
    public string DisplayName => DisplayNames.FromKilnName(Name);
}

/// <summary>One named call of the game: the call a listed function makes to another listed function at one place,
/// listed so a native mod can wrap just that call (<c>wrap_call</c>). C# mods read them; like <c>wrap</c>, wrapping is
/// native.</summary>
public sealed class GameFunctionNamedCall
{
    internal GameFunctionNamedCall(string name, string functionId, string displayName, string calleeId, bool available,
        string reason, int wrapperCount)
    {
        Name = name;
        FunctionId = functionId;
        DisplayName = displayName;
        CalleeId = calleeId;
        Available = available;
        Reason = reason;
        WrapperCount = wrapperCount;
    }

    /// <summary>The name to wrap it by: the function the call is in, <c>#</c>, the call's name.</summary>
    public string Name { get; }

    /// <summary>Canonical id of the function the call is in.</summary>
    public string FunctionId { get; }

    /// <summary>Human-readable name, never null or empty.</summary>
    public string DisplayName { get; }

    /// <summary>The call's place as the signature database names it (it ends in <c>Call</c>), the same <c>symbol</c> a
    /// native mod reads; never an address. Empty on a Kiln older than 1.0.</summary>
    public string Symbol { get; internal init; } = "";

    /// <summary>Canonical id of the function the call goes to; a wrapper has that function's signature.</summary>
    public string CalleeId { get; }

    /// <summary>True when a wrapper could be placed on it now.</summary>
    public bool Available { get; }

    /// <summary>Why it is not available; empty when it is.</summary>
    public string Reason { get; }

    /// <summary>Wrappers on it now.</summary>
    public int WrapperCount { get; }
}

/// <summary>One native wrapper on a named call.</summary>
public sealed class GameFunctionNamedCallWrapper
{
    internal GameFunctionNamedCallWrapper(string owner, string label, int priority, bool newestFirst)
    {
        Owner = owner;
        Label = label;
        Priority = priority;
        NewestFirst = newestFirst;
    }

    /// <summary>The mod or service that placed it.</summary>
    public string Owner { get; }

    /// <summary>Its label.</summary>
    public string Label { get; }

    /// <summary>Its priority in the call's chain (a higher one runs first).</summary>
    public int Priority { get; }

    /// <summary>It runs before the others of its priority.</summary>
    public bool NewestFirst { get; }
}

/// <summary>An active override conflict reported by <c>kiln.gate.functions</c>.</summary>
/// <param name="FunctionId">Canonical function id with competing overrides.</param>
/// <param name="DisplayName">Human-readable function name, never null or empty.</param>
/// <param name="Symbol">Backing sigdb symbol name.</param>
/// <param name="Kind">Conflict kind (for example <c>"override"</c>).</param>
/// <param name="Winner">Owner of the effective (latest) override.</param>
/// <param name="WinnerLabel">Diagnostic label of the winning override.</param>
/// <param name="Losers">Owners of earlier overrides superseded by <paramref name="Winner"/>.</param>
public sealed record GameFunctionConflict(
    string FunctionId,
    string DisplayName,
    string Symbol,
    string Kind,
    string Winner,
    string WinnerLabel,
    IReadOnlyList<string> Losers);

/// <summary>Immutable descriptor of a cataloged game function, carried by generated bindings or manual callers.</summary>
public sealed class GameFunctionDescriptor
{
    /// <summary>Creates a descriptor for a cataloged game function.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="stableId">Permanent numeric id from <c>ids.lock.json</c>.</param>
    /// <param name="symbol">Backing sigdb symbol name.</param>
    /// <param name="side">Process side where the function exists.</param>
    /// <param name="thread">Expected execution thread.</param>
    /// <param name="stability">Informational stability tier (the 1.0 promise covers only <see cref="GameFunctionStability.Advanced"/>).</param>
    /// <param name="modes">Allowed entry hook and call modes.</param>
    /// <param name="capability">Optional capability row name.</param>
    /// <param name="displayName">Optional human-readable display name; derived from <paramref name="id"/> when omitted.</param>
    /// <exception cref="ArgumentException"><paramref name="id"/> is null or empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="symbol"/> is null.</exception>
    public GameFunctionDescriptor(
        string id,
        uint stableId,
        string symbol,
        GameFunctionSide side,
        GameFunctionThread thread,
        GameFunctionStability stability,
        GameFunctionModes modes,
        string capability = "",
        string? displayName = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(symbol);
        Id = id;
        StableId = stableId;
        Symbol = symbol;
        Side = side;
        Thread = thread;
        Stability = stability;
        Modes = modes;
        Capability = capability ?? "";
        DisplayName = !string.IsNullOrWhiteSpace(displayName) ? displayName.Trim() : DisplayNames.FromKilnName(id);
    }

    /// <summary>Canonical Kiln function identifier.</summary>
    public string Id { get; }

    /// <summary>Permanent numeric id from <c>ids.lock.json</c>.</summary>
    public uint StableId { get; }

    /// <summary>Backing sigdb symbol name.</summary>
    public string Symbol { get; }

    /// <summary>Human-readable display name, never null or empty.</summary>
    public string DisplayName { get; }

    /// <summary>Process side on which this function exists.</summary>
    public GameFunctionSide Side { get; }

    /// <summary>Expected execution thread.</summary>
    public GameFunctionThread Thread { get; }

    /// <summary>Informational stability tier (the 1.0 promise covers only <see cref="GameFunctionStability.Advanced"/>).</summary>
    public GameFunctionStability Stability { get; }

    /// <summary>Allowed entry hook and call modes.</summary>
    public GameFunctionModes Modes { get; }

    /// <summary>Capability row gating this function, or empty when ungated.</summary>
    public string Capability { get; }
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct EntryCallState
{
    public int OrigCalled;
    public ulong OrigRax;
    public fixed byte OrigXmm0R[16];
    public uint StackSavedMask;
    public fixed ulong SavedStack[16];
}

/// <summary>An active entry hook call passed to a <see cref="GameFunctionHandler"/>. Valid only during the callback.</summary>
public readonly unsafe ref struct GameFunctionCall
{
    private readonly GameFunctionsNative.CallRaw* _call;
    private readonly EntryCallState* _state;

    internal GameFunctionCall(GameFunctionsNative.CallRaw* call, EntryCallState* state = null)
    {
        _call = call;
        _state = state;
    }

    private GameFunctionsNative.CallRaw* RequireCall() =>
        _call != null ? _call : throw new InvalidOperationException("GameFunctionCall is not bound to an active call");

    /// <summary>Stable numeric id of the game function being called.</summary>
    public uint FunctionId => RequireCall()->FuncId;

    /// <summary>Return address of the native caller, or 0 if unknown.</summary>
    public nuint Caller => RequireCall()->Caller;

    /// <summary>True if a <see cref="GameFunctionPhase.Before"/> handler cancelled the call. A cancelled call runs only
    /// the <see cref="GameFunctionPhase.After"/> handlers it reached: those of a mod whose Before on this function ran,
    /// and those (of a mod with no Before here) that sit above the cancelling Before in chain order.</summary>
    public bool Cancelled => (RequireCall()->Flags & GameFunctionsNative.CallCancelled) != 0;

    /// <summary>True in an <see cref="GameFunctionPhase.After"/> handler while the call is unwinding (the original or
    /// an override threw or faulted): there is no result to read; undo only what the paired Before set up.</summary>
    public bool Unwinding => (RequireCall()->Flags & GameFunctionsNative.CallUnwinding) != 0;

    /// <summary>True if an <see cref="GameFunctionPhase.Override"/> handler is active on this call.</summary>
    public bool Overridden => (RequireCall()->Flags & GameFunctionsNative.CallOverridden) != 0;

    /// <summary>True once <see cref="CallOriginal"/> has invoked the underlying function.</summary>
    public bool OriginalCalled => (RequireCall()->Flags & GameFunctionsNative.CallOrigCalled) != 0;

    /// <summary>Marks this call cancelled (honoured during <see cref="GameFunctionPhase.Before"/> when the function permits <see cref="GameFunctionModes.Cancel"/>).</summary>
    public void Cancel() => RequireCall()->Flags |= GameFunctionsNative.CallCancelled;

    /// <summary>Invokes the underlying original function (or active test fake) at most once during an <see cref="GameFunctionPhase.Override"/> handler.</summary>
    /// <exception cref="InvalidOperationException">Called outside an active override invocation or when <c>kiln.gate.functions</c> is unavailable.</exception>
    public void CallOriginal()
    {
        var call = RequireCall();
        var t = GameFunctionsNative.T;
        if (t == null || t->CallOriginal == null)
            throw new InvalidOperationException("kiln.gate.functions is unavailable");
        var rc = t->CallOriginal(call);
        if (rc != GameFunctionsNative.Ok)
            throw new InvalidOperationException($"GameFunctionCall.CallOriginal failed: {GameFunctionsNative.Describe(rc)}");
        if (_state != null && _state->OrigCalled == 0 && call->Frame != null)
        {
            _state->OrigRax = call->Frame->Rax;
            Unsafe.CopyBlockUnaligned(_state->OrigXmm0R, call->Frame->Xmm0R, 16);
            _state->OrigCalled = 1;
        }
    }

    private HooksNative.CallFrame* RequireFrame()
    {
        var f = RequireCall()->Frame;
        if (f == null) throw new InvalidOperationException("call has no active frame");
        return f;
    }

    private ulong* IntSlot(int pos)
    {
        var f = RequireFrame();
        if ((uint)pos < 4) return &f->Gpr[0] + pos;
        if (pos < 4 || pos >= HooksNative.MaxPositions)
            throw new ArgumentOutOfRangeException(nameof(pos), $"argument position must be in 0..{HooksNative.MaxPositions - 1}");
        if (f->Stack == null)
            throw new InvalidOperationException($"argument position {pos} requires stack arguments, but the call frame has none");
        return f->Stack + (pos - 4);
    }

    private byte* FloatSlot(int pos)
    {
        var f = RequireFrame();
        if ((uint)pos < 4) return &f->Xmm[0] + 16 * pos;
        return (byte*)IntSlot(pos);
    }

    private void SaveStackSlotBeforeWrite(int pos, ulong* slot)
    {
        if (pos < 4 || _state == null) return;
        var idx = pos - 4;
        var bit = 1u << idx;
        if ((_state->StackSavedMask & bit) == 0)
        {
            _state->SavedStack[idx] = *slot;
            _state->StackSavedMask |= bit;
        }
    }

    /// <summary>Reads the 64-bit integer or pointer argument at position <paramref name="pos"/> (0..19).</summary>
    /// <param name="pos">Zero-based Win64 argument position.</param>
    /// <returns>The raw 64-bit signed integer value.</returns>
    public long ArgInt(int pos) => unchecked((long)*IntSlot(pos));

    /// <summary>Writes the 64-bit integer or pointer argument at position <paramref name="pos"/> (0..19).</summary>
    /// <param name="pos">Zero-based Win64 argument position.</param>
    /// <param name="v">Value to write.</param>
    public void SetArgInt(int pos, long v)
    {
        var slot = IntSlot(pos);
        SaveStackSlotBeforeWrite(pos, slot);
        *slot = unchecked((ulong)v);
    }

    /// <summary>Reads the 32-bit floating-point argument at position <paramref name="pos"/> (0..19).</summary>
    /// <param name="pos">Zero-based Win64 argument position.</param>
    /// <returns>The 32-bit float value.</returns>
    public float ArgF32(int pos) => *(float*)FloatSlot(pos);

    /// <summary>Writes the 32-bit floating-point argument at position <paramref name="pos"/> (0..19).</summary>
    /// <param name="pos">Zero-based Win64 argument position.</param>
    /// <param name="v">Value to write.</param>
    public void SetArgF32(int pos, float v)
    {
        var slot = FloatSlot(pos);
        if (pos >= 4) SaveStackSlotBeforeWrite(pos, (ulong*)slot);
        *(float*)slot = v;
    }

    /// <summary>Reads the 64-bit floating-point argument at position <paramref name="pos"/> (0..19).</summary>
    /// <param name="pos">Zero-based Win64 argument position.</param>
    /// <returns>The 64-bit double value.</returns>
    public double ArgF64(int pos) => *(double*)FloatSlot(pos);

    /// <summary>Writes the 64-bit floating-point argument at position <paramref name="pos"/> (0..19).</summary>
    /// <param name="pos">Zero-based Win64 argument position.</param>
    /// <param name="v">Value to write.</param>
    public void SetArgF64(int pos, double v)
    {
        var slot = FloatSlot(pos);
        if (pos >= 4) SaveStackSlotBeforeWrite(pos, (ulong*)slot);
        *(double*)slot = v;
    }

    /// <summary>Reads the integer or pointer return register (<c>rax</c>).</summary>
    /// <returns>The 64-bit return value.</returns>
    public long RetInt() => unchecked((long)RequireFrame()->Rax);

    /// <summary>Writes the integer or pointer return register (<c>rax</c>).</summary>
    /// <param name="v">Value to write.</param>
    public void SetRetInt(long v) => RequireFrame()->Rax = unchecked((ulong)v);

    /// <summary>Reads the 32-bit floating-point return register (low 4 bytes of <c>xmm0</c>).</summary>
    /// <returns>The 32-bit float return value.</returns>
    public float RetF32() => *(float*)RequireFrame()->Xmm0R;

    /// <summary>Writes the 32-bit floating-point return register (low 4 bytes of <c>xmm0</c>).</summary>
    /// <param name="v">Value to write.</param>
    public void SetRetF32(float v) => *(float*)RequireFrame()->Xmm0R = v;

    /// <summary>Reads the 64-bit floating-point return register (low 8 bytes of <c>xmm0</c>).</summary>
    /// <returns>The 64-bit double return value.</returns>
    public double RetF64() => *(double*)RequireFrame()->Xmm0R;

    /// <summary>Writes the 64-bit floating-point return register (low 8 bytes of <c>xmm0</c>).</summary>
    /// <param name="v">Value to write.</param>
    public void SetRetF64(double v) => *(double*)RequireFrame()->Xmm0R = v;
}

/// <summary>Entry hook handler invoked by <see cref="GameFunctions"/>.</summary>
/// <param name="call">Active call context valid for the duration of the handler.</param>
public delegate void GameFunctionHandler(ref GameFunctionCall call);

/// <summary>Mid-function tap handler invoked by <see cref="GameFunctions"/>.</summary>
/// <param name="regs">Register snapshot at the tap point; writes outside the tap's write mask are discarded.</param>
/// <param name="caller">Return address of the native caller, or 0 if unknown.</param>
public delegate void GameFunctionTapHandler(ref Registers regs, nuint caller);

/// <summary>
/// Managed interface to Kiln's canonical <c>gameFunctions</c> registry (<c>kiln.gate.functions</c> v1): inspect
/// cataloged game functions and override conflicts, and subscribe to mod entry hooks and mid-function register
/// taps with single-hook multiplexing and automatic unload cleanup.
/// </summary>
public static unsafe partial class GameFunctions
{
    internal sealed class EntryReg(
        GameFunctionHandler handler,
        GameFunctionPhase phase,
        ModContext mod,
        StrongBox<long> inFlight,
        long cookie,
        long install,
        Action? onDisabled = null) : Hooks.Reg(mod, inFlight, cookie, install)
    {
        public readonly GameFunctionHandler Handler = handler;
        public readonly GameFunctionPhase Phase = phase;
        public Action? OnDisabled = onDisabled;  // taken once (Interlocked.Exchange) by DisabledDispatch
    }

    internal sealed class TapReg(
        GameFunctionTapHandler handler,
        ModContext mod,
        StrongBox<long> inFlight,
        long cookie,
        long install,
        Action? onDisabled = null) : Hooks.Reg(mod, inFlight, cookie, install)
    {
        public readonly GameFunctionTapHandler Handler = handler;
        public Action? OnDisabled = onDisabled;
    }

    private static readonly ConcurrentDictionary<long, EntryReg> EntrySubs = new();
    private static readonly ConcurrentDictionary<long, TapReg> TapSubs = new();
    internal static int EntrySubCount => EntrySubs.Count;
    internal static int TapSubCount => TapSubs.Count;
    private static long _nextCookie;
    private static long _nextInstall;

    /// <summary>True when the native <c>kiln.gate.functions</c> v1 service is loaded on this build
    /// or at least one community library game function is published.</summary>
    public static bool Available => GameFunctionsNative.Available || LibraryGameCatalog.HasAny();

    /// <summary>Returns metadata and live status for every cataloged game function.</summary>
    /// <returns>All registered game functions, or an empty list when <see cref="Available"/> is false.</returns>
    public static IReadOnlyList<GameFunctionInfo> All()
    {
        var t = GameFunctionsNative.T;
        if (t != null && t->Count != null && t->At != null)
        {
            var nativeCount = t->Count();
            if (nativeCount == 0) return [];
            var list = new List<GameFunctionInfo>((int)Math.Min(nativeCount, 65536u));
            for (uint i = 0; i < nativeCount; i++)
            {
                if (GameFunctionsNative.TryAt(i, out var raw))
                    list.Add(ToInfo(ref raw));
            }
            return list;
        }

        var community = LibraryGameCatalog.Snapshot();
        if (community.Length == 0) return [];
        var fallback = new List<GameFunctionInfo>(community.Length);
        foreach (var row in community)
            fallback.Add(ToCommunityInfo(row));
        return fallback;
    }

    /// <summary>Looks up a cataloged game function by its canonical id.</summary>
    /// <param name="id">Canonical Kiln function id (for example <c>"combat.applyDamage"</c>).</param>
    /// <returns>The current metadata, including unavailable entries, or null if the ID is unknown.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is null or empty.</exception>
    public static GameFunctionInfo? Find(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (GameFunctionsNative.T != null)
            return GameFunctionsNative.TryFind(id, out var raw) ? ToInfo(ref raw) : null;

        return LibraryGameCatalog.TryFind(id, out var row) ? ToCommunityInfo(row) : null;
    }

    /// <summary>Looks up a cataloged game function by its backing sigdb symbol name.</summary>
    /// <param name="symbol">Backing sigdb symbol name.</param>
    /// <returns>The function metadata, or null if not found or unavailable.</returns>
    /// <exception cref="ArgumentException"><paramref name="symbol"/> is null or empty.</exception>
    public static GameFunctionInfo? FindBySymbol(string symbol)
    {
        ArgumentException.ThrowIfNullOrEmpty(symbol);
        return GameFunctionsNative.TryFindBySymbol(symbol, out var raw) ? ToInfo(ref raw) : null;
    }

    /// <summary>Looks up a declared mid-function tap by parent function id and tap name.</summary>
    /// <param name="id">Canonical id of the parent game function.</param>
    /// <param name="tapName">Name of the tap within the parent function.</param>
    /// <returns>The tap metadata, or null if not found or unavailable.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> or <paramref name="tapName"/> is null or empty.</exception>
    public static GameFunctionTapInfo? FindTap(string id, string tapName)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentException.ThrowIfNullOrEmpty(tapName);
        if (!GameFunctionsNative.TryFind(id, out var fn)) return null;
        for (uint ti = 0; ti < fn.TapCount; ti++)
        {
            if (GameFunctionsNative.TryTapInfo(fn.StableId, ti, out var raw) &&
                string.Equals(GameFunctionsNative.ReadCString(raw.Name, 64), tapName, StringComparison.Ordinal))
            {
                return ToTapInfo(ref raw);
            }
        }
        return null;
    }

    /// <summary>True when <paramref name="descriptor"/>'s function resolved on this game build (or is hooked): one
    /// lock-free read, cheap enough to ask on every call.</summary>
    /// <param name="descriptor">Function descriptor.</param>
    /// <returns>False for an unknown ID or a function that is currently unavailable or unresolved.</returns>
    [AnyThread]
    public static bool IsResolved(GameFunctionDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (GameFunctionsNative.T != null)
            return descriptor.StableId != 0 && IsResolvedState(GameFunctionsNative.StateOf(descriptor.StableId));
        return LibraryGameCatalog.TryFind(descriptor.Id, out var row) &&
            (descriptor.StableId == 0 || descriptor.StableId == LibraryGameCatalog.DeriveStableId(row.Id)) &&
            IsResolvedState((uint)ToCommunityState(row.State));
    }

    /// <summary>True when the function <paramref name="id"/> resolved on this game build (or is hooked).</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <returns>False when unresolved, unavailable on this side or capability-gated, unknown, or the service is missing.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is null or empty.</exception>
    [AnyThread]
    public static bool IsResolved(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (GameFunctionsNative.T != null)
            return GameFunctionsNative.TryFind(id, out var raw) && IsResolvedState(GameFunctionsNative.StateOf(raw.StableId));
        return IsCommunityResolved(id);
    }

    private static bool IsResolvedState(uint state) =>
        state is (uint)GameFunctionState.Resolved or (uint)GameFunctionState.Hooked;

    /// <summary>The named calls inside a cataloged function, in catalog order.</summary>
    /// <param name="id">Canonical id of the function the calls are in.</param>
    /// <returns>Its named calls, or an empty list when it has none, the id is unknown or the service is unavailable.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is null or empty.</exception>
    public static IReadOnlyList<GameFunctionNamedCall> NamedCalls(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (!GameFunctionsNative.TryFind(id, out var fn)) return [];
        List<GameFunctionNamedCall>? list = null;
        for (uint i = 0; GameFunctionsNative.TryCallAt(fn.StableId, i, out var raw); i++)
            (list ??= []).Add(ToNamedCall(ref raw));
        return list ?? (IReadOnlyList<GameFunctionNamedCall>)[];
    }

    /// <summary>Looks up a named call, such as <c>"world.playerSystem#jumpLearned"</c>.</summary>
    /// <param name="name">The function's id, <c>#</c>, the call's name.</param>
    /// <returns>The call and whether it can be wrapped now, or null if there is no such name or no service.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    public static GameFunctionNamedCall? FindNamedCall(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return GameFunctionsNative.TryFindCall(name, out var raw) ? ToNamedCall(ref raw) : null;
    }

    /// <summary>Who wraps a named call, in the order they run.</summary>
    /// <param name="name">The function's id, <c>#</c>, the call's name.</param>
    /// <returns>The wrappers, or an empty list when there are none, the name is unknown or there is no service.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    public static IReadOnlyList<GameFunctionNamedCallWrapper> NamedCallWrappers(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        List<GameFunctionNamedCallWrapper>? list = null;
        for (uint i = 0; GameFunctionsNative.TryCallLink(name, i, out var raw); i++)
            (list ??= []).Add(new GameFunctionNamedCallWrapper(
                GameFunctionsNative.ReadCString(raw.Owner, 64), GameFunctionsNative.ReadCString(raw.Label, 96),
                raw.Priority, raw.NewestFirst != 0));
        return list ?? (IReadOnlyList<GameFunctionNamedCallWrapper>)[];
    }

    private static GameFunctionNamedCall ToNamedCall(ref GameFunctionsNative.CallPointInfoRaw raw)
    {
        fixed (GameFunctionsNative.CallPointInfoRaw* r = &raw)
        {
            var name = GameFunctionsNative.ReadCString(r->Name, 128);
            var hash = name.IndexOf('#');
            var functionId = hash < 0 ? name : name[..hash];
            var displayName = GameFunctionsNative.ReadCString(r->DisplayName, 96);
            if (displayName.Length == 0) displayName = DisplayNames.FromKilnName(hash < 0 ? name : name[(hash + 1)..]);
            return new GameFunctionNamedCall(name, functionId, displayName, GameFunctionsNative.ReadCString(r->Callee, 96),
                r->Available != 0, GameFunctionsNative.ReadCString(r->Reason, 248), (int)r->Wrappers)
            { Symbol = GameFunctionsNative.ReadCString(r->Symbol, 96) };
        }
    }

    /// <summary>Returns all active override conflicts currently reported by <c>kiln.gate.functions</c>
    /// and published community library game functions.</summary>
    /// <returns>Active override conflicts, or an empty list when none exist or the service is unavailable.</returns>
    public static IReadOnlyList<GameFunctionConflict> Conflicts()
    {
        if (GameFunctionsNative.T != null)
        {
            var json = GameFunctionsNative.ReadReportJson();
            if (string.IsNullOrEmpty(json)) return [];
            List<GameFunctionConflict>? nativeResult = null;
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("conflicts", out var arr) &&
                    arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var funcId = GetStr(item, "function");
                        if (funcId.Length == 0) continue;
                        var displayName = GetStr(item, "displayName");
                        if (displayName.Length == 0) displayName = DisplayNames.FromKilnName(funcId);
                        var symbol = GetStr(item, "symbol");
                        var kind = GetStr(item, "kind");
                        if (kind.Length == 0) kind = "override";
                        // A refused wrapper on a named call is no override conflict: FindNamedCall gives its reason.
                        if (kind == "call") continue;
                        var winner = GetStr(item, "winner");
                        var winnerLabel = GetStr(item, "winnerLabel");
                        var losers = new List<string>();
                        if (item.TryGetProperty("losers", out var losersEl) && losersEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var l in losersEl.EnumerateArray())
                            {
                                if (l.ValueKind == JsonValueKind.String)
                                {
                                    var s = l.GetString() ?? "";
                                    if (s.Length > 0) losers.Add(s);
                                }
                                else if (l.ValueKind == JsonValueKind.Object)
                                {
                                    var owner = GetStr(l, "owner");
                                    if (owner.Length == 0) owner = GetStr(l, "label");
                                    if (owner.Length > 0) losers.Add(owner);
                                }
                            }
                        }
                        (nativeResult ??= []).Add(new GameFunctionConflict(funcId, displayName, symbol, kind, winner, winnerLabel, losers));
                    }
                }
            }
            catch (JsonException)
            {
                return [];
            }
            return nativeResult ?? (IReadOnlyList<GameFunctionConflict>)[];
        }

        var community = LibraryGameCatalog.Snapshot();
        if (community.Length == 0) return [];
        List<GameFunctionConflict>? result = null;
        foreach (var row in community)
        {
            if (row.Overrides.Length < 2 || row.State is not ("resolved" or "hooked")) continue;
            var displayName = DisplayNames.FromKilnName(row.Id);
            var winner = row.Overrides[^1];
            var losers = row.Overrides[..^1];
            (result ??= []).Add(new GameFunctionConflict(row.Id, displayName, "", "override", winner, row.Id, losers));
        }

        return result ?? (IReadOnlyList<GameFunctionConflict>)[];
    }

    private static bool IsCommunityResolved(string id) =>
        LibraryGameCatalog.TryFind(id, out var row) && IsResolvedState((uint)ToCommunityState(row.State));

    private static GameFunctionInfo ToCommunityInfo(LibraryGameRow row)
    {
        var state = ToCommunityState(row.State);
        var resolved = IsResolvedState((uint)state);
        var side = row.Role switch
        {
            LibraryRole.Authority => GameFunctionSide.Server,
            LibraryRole.Client => GameFunctionSide.Client,
            _ => GameFunctionSide.Both,
        };
        var thread = row.Role switch
        {
            LibraryRole.Authority => GameFunctionThread.ServerTick,
            LibraryRole.Client => GameFunctionThread.ClientMain,
            _ => GameFunctionThread.Any,
        };
        var overrides = row.Overrides.Length;
        return new GameFunctionInfo(
            row.Id,
            LibraryGameCatalog.DeriveStableId(row.Id),
            "",
            DisplayNames.FromKilnName(row.Id),
            "",
            side,
            thread,
            GameFunctionStability.Advanced,
            ToCommunityModes(row.Modes),
            0,
            state,
            row.Subscribers.Length,
            overrides,
            resolved && overrides >= 2 ? 1 : 0,
            resolved);
    }

    private static GameFunctionState ToCommunityState(string state) => state switch
    {
        "resolved" => GameFunctionState.Resolved,
        "hooked" => GameFunctionState.Hooked,
        "faulted" => GameFunctionState.Faulted,
        _ => GameFunctionState.Unavailable,
    };

    private static GameFunctionModes ToCommunityModes(string[] modes)
    {
        var result = GameFunctionModes.None;
        foreach (var mode in modes)
        {
            result |= mode switch
            {
                "call" => GameFunctionModes.Call,
                "observe" => GameFunctionModes.Observe,
                "before" => GameFunctionModes.Before,
                "after" => GameFunctionModes.After,
                "cancel" => GameFunctionModes.Cancel,
                "override" => GameFunctionModes.Override,
                _ => GameFunctionModes.None,
            };
        }
        if ((result & GameFunctionModes.Before) == 0)
            result &= ~GameFunctionModes.Cancel;
        return result;
    }

    // ---- Entry subscriptions ----

    /// <summary>Subscribes a read-only <see cref="GameFunctionPhase.Observe"/> handler to <paramref name="id"/>.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="handler">Callback invoked on a read-only call snapshot after execution completes.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Observe(string id, GameFunctionHandler handler, int priority = 0)
        => SubscribeEntry("GameFunctions.Observe", id, 0, GameFunctionPhase.Observe, handler, priority);

    /// <summary>Subscribes a read-only <see cref="GameFunctionPhase.Observe"/> handler using <paramref name="descriptor"/>.</summary>
    /// <param name="descriptor">Function descriptor.</param>
    /// <param name="handler">Callback invoked on a read-only call snapshot after execution completes.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Observe(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeEntry("GameFunctions.Observe", descriptor.Id, descriptor.StableId, GameFunctionPhase.Observe, handler, priority);
    }

    /// <summary>Subscribes a <see cref="GameFunctionPhase.Before"/> handler to <paramref name="id"/>.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="handler">Callback invoked before the original function runs.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Before(string id, GameFunctionHandler handler, int priority = 0)
        => SubscribeEntry("GameFunctions.Before", id, 0, GameFunctionPhase.Before, handler, priority);

    /// <summary>Subscribes a <see cref="GameFunctionPhase.Before"/> handler using <paramref name="descriptor"/>.</summary>
    /// <param name="descriptor">Function descriptor.</param>
    /// <param name="handler">Callback invoked before the original function runs.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Before(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeEntry("GameFunctions.Before", descriptor.Id, descriptor.StableId, GameFunctionPhase.Before, handler, priority);
    }

    /// <summary>Subscribes an <see cref="GameFunctionPhase.After"/> handler to <paramref name="id"/>.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="handler">Callback invoked after the original or override completes.</param>
    /// <param name="priority">Lower priority runs first (LIFO nesting with <see cref="Before(string, GameFunctionHandler, int)"/>).</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult After(string id, GameFunctionHandler handler, int priority = 0)
        => SubscribeEntry("GameFunctions.After", id, 0, GameFunctionPhase.After, handler, priority);

    /// <summary>Subscribes an <see cref="GameFunctionPhase.After"/> handler using <paramref name="descriptor"/>.</summary>
    /// <param name="descriptor">Function descriptor.</param>
    /// <param name="handler">Callback invoked after the original or override completes.</param>
    /// <param name="priority">Lower priority runs first (LIFO nesting).</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult After(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeEntry("GameFunctions.After", descriptor.Id, descriptor.StableId, GameFunctionPhase.After, handler, priority);
    }

    /// <summary>Subscribes an <see cref="GameFunctionPhase.Override"/> handler to <paramref name="id"/>.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="handler">Callback replacing or wrapping the original function.</param>
    /// <param name="priority">Diagnostic priority hint (latest override registration wins on conflict).</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Override(string id, GameFunctionHandler handler, int priority = 0)
        => SubscribeEntry("GameFunctions.Override", id, 0, GameFunctionPhase.Override, handler, priority);

    /// <summary>Subscribes an <see cref="GameFunctionPhase.Override"/> handler using <paramref name="descriptor"/>.</summary>
    /// <param name="descriptor">Function descriptor.</param>
    /// <param name="handler">Callback replacing or wrapping the original function.</param>
    /// <param name="priority">Diagnostic priority hint (latest override registration wins on conflict).</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Override(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeEntry("GameFunctions.Override", descriptor.Id, descriptor.StableId, GameFunctionPhase.Override, handler, priority);
    }

    // ---- Tap subscriptions ----

    /// <summary>Subscribes a read-only <see cref="GameFunctionTapMode.Observe"/> handler to a mid-function tap.</summary>
    /// <param name="id">Canonical id of the parent game function.</param>
    /// <param name="tapName">Declared tap name.</param>
    /// <param name="handler">Callback receiving a read-only register snapshot.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult TapObserve(string id, string tapName, GameFunctionTapHandler handler, int priority = 0)
        => SubscribeTap("GameFunctions.TapObserve", id, 0, tapName, GameFunctionTapMode.Observe, handler, priority);

    /// <summary>Subscribes a read-only <see cref="GameFunctionTapMode.Observe"/> handler to a mid-function tap using <paramref name="descriptor"/>.</summary>
    /// <param name="descriptor">Parent function descriptor.</param>
    /// <param name="tapName">Declared tap name.</param>
    /// <param name="handler">Callback receiving a read-only register snapshot.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult TapObserve(GameFunctionDescriptor descriptor, string tapName, GameFunctionTapHandler handler, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeTap("GameFunctions.TapObserve", descriptor.Id, descriptor.StableId, tapName, GameFunctionTapMode.Observe, handler, priority);
    }

    /// <summary>Subscribes a writable <see cref="GameFunctionTapMode.Modify"/> handler to a mid-function tap.</summary>
    /// <param name="id">Canonical id of the parent game function.</param>
    /// <param name="tapName">Declared tap name.</param>
    /// <param name="handler">Callback modifying registers permitted by the tap's write mask.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult TapModify(string id, string tapName, GameFunctionTapHandler handler, int priority = 0)
        => SubscribeTap("GameFunctions.TapModify", id, 0, tapName, GameFunctionTapMode.Modify, handler, priority);

    /// <summary>Subscribes a writable <see cref="GameFunctionTapMode.Modify"/> handler to a mid-function tap using <paramref name="descriptor"/>.</summary>
    /// <param name="descriptor">Parent function descriptor.</param>
    /// <param name="tapName">Declared tap name.</param>
    /// <param name="handler">Callback modifying registers permitted by the tap's write mask.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult TapModify(GameFunctionDescriptor descriptor, string tapName, GameFunctionTapHandler handler, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeTap("GameFunctions.TapModify", descriptor.Id, descriptor.StableId, tapName, GameFunctionTapMode.Modify, handler, priority);
    }

    // ---- Subscriptions with an on-disabled callback ----
    // onDisabled runs once (on the faulting thread, as this mod) when Kiln switches the subscription off after a native
    // fault: its own, or one of another subscription this mod holds on the same function (a Before/After pair or a tap
    // never runs half). Not when the handle is removed or the mod unloads. A managed exception in a handler is caught
    // and logged and does not switch anything off.

    /// <summary>Like <see cref="Observe(string, GameFunctionHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="handler">Callback invoked on a read-only call snapshot after execution completes.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Observe(string id, GameFunctionHandler handler, int priority, Action onDisabled)
        => SubscribeEntry("GameFunctions.Observe", id, 0, GameFunctionPhase.Observe, handler, priority, RequireOnDisabled(onDisabled));

    /// <summary>Like <see cref="Observe(GameFunctionDescriptor, GameFunctionHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="descriptor">Function descriptor.</param>
    /// <param name="handler">Callback invoked on a read-only call snapshot after execution completes.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Observe(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority, Action onDisabled)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeEntry("GameFunctions.Observe", descriptor.Id, descriptor.StableId, GameFunctionPhase.Observe, handler, priority, RequireOnDisabled(onDisabled));
    }

    /// <summary>Like <see cref="Before(string, GameFunctionHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="handler">Callback invoked before the original function runs.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Before(string id, GameFunctionHandler handler, int priority, Action onDisabled)
        => SubscribeEntry("GameFunctions.Before", id, 0, GameFunctionPhase.Before, handler, priority, RequireOnDisabled(onDisabled));

    /// <summary>Like <see cref="Before(GameFunctionDescriptor, GameFunctionHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="descriptor">Function descriptor.</param>
    /// <param name="handler">Callback invoked before the original function runs.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Before(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority, Action onDisabled)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeEntry("GameFunctions.Before", descriptor.Id, descriptor.StableId, GameFunctionPhase.Before, handler, priority, RequireOnDisabled(onDisabled));
    }

    /// <summary>Like <see cref="After(string, GameFunctionHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="handler">Callback invoked after the original or override completes.</param>
    /// <param name="priority">Lower priority runs first (LIFO nesting).</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult After(string id, GameFunctionHandler handler, int priority, Action onDisabled)
        => SubscribeEntry("GameFunctions.After", id, 0, GameFunctionPhase.After, handler, priority, RequireOnDisabled(onDisabled));

    /// <summary>Like <see cref="After(GameFunctionDescriptor, GameFunctionHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="descriptor">Function descriptor.</param>
    /// <param name="handler">Callback invoked after the original or override completes.</param>
    /// <param name="priority">Lower priority runs first (LIFO nesting).</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult After(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority, Action onDisabled)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeEntry("GameFunctions.After", descriptor.Id, descriptor.StableId, GameFunctionPhase.After, handler, priority, RequireOnDisabled(onDisabled));
    }

    /// <summary>Like <see cref="Override(string, GameFunctionHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="handler">Callback replacing or wrapping the original function.</param>
    /// <param name="priority">Diagnostic priority hint (latest override registration wins on conflict).</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Override(string id, GameFunctionHandler handler, int priority, Action onDisabled)
        => SubscribeEntry("GameFunctions.Override", id, 0, GameFunctionPhase.Override, handler, priority, RequireOnDisabled(onDisabled));

    /// <summary>Like <see cref="Override(GameFunctionDescriptor, GameFunctionHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="descriptor">Function descriptor.</param>
    /// <param name="handler">Callback replacing or wrapping the original function.</param>
    /// <param name="priority">Diagnostic priority hint (latest override registration wins on conflict).</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult Override(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority, Action onDisabled)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeEntry("GameFunctions.Override", descriptor.Id, descriptor.StableId, GameFunctionPhase.Override, handler, priority, RequireOnDisabled(onDisabled));
    }

    /// <summary>Like <see cref="TapObserve(string, string, GameFunctionTapHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="id">Canonical id of the parent game function.</param>
    /// <param name="tapName">Declared tap name.</param>
    /// <param name="handler">Callback receiving a read-only register snapshot.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult TapObserve(string id, string tapName, GameFunctionTapHandler handler, int priority, Action onDisabled)
        => SubscribeTap("GameFunctions.TapObserve", id, 0, tapName, GameFunctionTapMode.Observe, handler, priority, RequireOnDisabled(onDisabled));

    /// <summary>Like <see cref="TapObserve(GameFunctionDescriptor, string, GameFunctionTapHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="descriptor">Parent function descriptor.</param>
    /// <param name="tapName">Declared tap name.</param>
    /// <param name="handler">Callback receiving a read-only register snapshot.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult TapObserve(GameFunctionDescriptor descriptor, string tapName, GameFunctionTapHandler handler, int priority, Action onDisabled)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeTap("GameFunctions.TapObserve", descriptor.Id, descriptor.StableId, tapName, GameFunctionTapMode.Observe, handler, priority, RequireOnDisabled(onDisabled));
    }

    /// <summary>Like <see cref="TapModify(string, string, GameFunctionTapHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="id">Canonical id of the parent game function.</param>
    /// <param name="tapName">Declared tap name.</param>
    /// <param name="handler">Callback modifying registers permitted by the tap's write mask.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult TapModify(string id, string tapName, GameFunctionTapHandler handler, int priority, Action onDisabled)
        => SubscribeTap("GameFunctions.TapModify", id, 0, tapName, GameFunctionTapMode.Modify, handler, priority, RequireOnDisabled(onDisabled));

    /// <summary>Like <see cref="TapModify(GameFunctionDescriptor, string, GameFunctionTapHandler, int)"/>, with <paramref name="onDisabled"/> run if Kiln switches the subscription off after a fault.</summary>
    /// <param name="descriptor">Parent function descriptor.</param>
    /// <param name="tapName">Declared tap name.</param>
    /// <param name="handler">Callback modifying registers permitted by the tap's write mask.</param>
    /// <param name="priority">Higher priority runs first.</param>
    /// <param name="onDisabled">Run once if Kiln switches this subscription off after a fault.</param>
    /// <returns>The subscription outcome and handle.</returns>
    [AdvancedApi, AnyThread]
    public static HookResult TapModify(GameFunctionDescriptor descriptor, string tapName, GameFunctionTapHandler handler, int priority, Action onDisabled)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return SubscribeTap("GameFunctions.TapModify", descriptor.Id, descriptor.StableId, tapName, GameFunctionTapMode.Modify, handler, priority, RequireOnDisabled(onDisabled));
    }

    private static Action RequireOnDisabled(Action onDisabled)
    {
        ArgumentNullException.ThrowIfNull(onDisabled);
        return onDisabled;
    }

    // ---- Internal subscription implementation ----

    private static HookResult SubscribeEntry(string api, string id, uint stableHint, GameFunctionPhase phase,
        GameFunctionHandler handler, int priority, Action? onDisabled = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(handler);
        var mod = HooksGate.RequireMod(api);
        var t = GameFunctionsNative.T;
        if (t == null || t->Subscribe == null)
            return Refused(mod, id, Unavailable);

        if (!TryResolveFunction(id, stableHint, out var info))
            return Refused(mod, id, $"gameFunctions: unknown function '{id}'");

        var stableId = info.StableId;
        HookResult? Attempt(int attempt) => SubscribeEntryOnce(api, mod, id, stableId, phase, handler, priority, onDisabled, attempt);
        return Attempt(1) ?? Pend(api, mod, id, Attempt);
    }

    // Attempt `attempt` (1-based) of an entry subscription: the result, or null when kiln.hooks could not check every
    // thread before writing the function's first hook (nothing written) and an attempt is left (Unchecked below).
    private static HookResult? SubscribeEntryOnce(string api, ModContext mod, string id, uint stableId,
        GameFunctionPhase phase, GameFunctionHandler handler, int priority, Action? onDisabled, int attempt)
    {
        var t = GameFunctionsNative.T;
        if (t == null || t->Subscribe == null)
            return Refused(mod, id, Unavailable);
        var owner = OwnerOf(mod);
        var labelBytes = Encoding.UTF8.GetBytes(id);
        lock (HooksGate.Lifecycle)
        {
            HooksGate.RequireOpen(api, mod);
            var inFlight = HooksGate.Current(mod).InFlight;
            var cookie = Interlocked.Increment(ref _nextCookie);
            var install = Interlocked.Increment(ref _nextInstall);
            var reg = new EntryReg(handler, phase, mod, inFlight, cookie, install, onDisabled);
            EntrySubs[cookie] = reg;

            ulong native = 0;
            int rc;
            fixed (byte* lp = labelBytes)
            {
                var desc = new GameFunctionsNative.SubDescRaw
                {
                    Size = (uint)sizeof(GameFunctionsNative.SubDescRaw),
                    FuncId = stableId,
                    Phase = (uint)phase,
                    Priority = priority,
                    Flags = GameFunctionsNative.SubChecked | GameFunctionsNative.SubAdvancedMod,
                    Label = new GameFunctionsNative.StrRaw { Ptr = lp, Len = (nuint)labelBytes.Length },
                    OnDisabled = &DisabledDispatch,
                };
                rc = t->Subscribe(owner, &desc, &EntryDispatch, (void*)(nint)cookie, &native);
            }
            if (rc != GameFunctionsNative.Ok)
            {
                EntrySubs.TryRemove(KeyValuePair.Create(cookie, reg));
                return rc == HooksNative.Unchecked ? Unchecked(mod, id, attempt) : Refused(mod, id, FormatRefusal(id, rc));
            }
            reg.Native = native;
            if (!mod.Alive || mod.Unloading)
            {
                EntrySubs.TryRemove(KeyValuePair.Create(cookie, reg));
                if (t->Unsubscribe != null && native != 0) t->Unsubscribe(native);
                HooksGate.Untrack(mod);
                throw !mod.Alive ? HooksGate.Retired(api, mod) : HooksGate.Unloading(api, mod);
            }
            mod.Log.Info($"hooks: gameFunctions {phase} on {id} (priority {priority})");
            return new HookResult(true, null, new HookHandle(cookie, native, install, isGameFunction: true));
        }
    }

    private static HookResult SubscribeTap(string api, string id, uint stableHint, string tapName,
        GameFunctionTapMode mode, GameFunctionTapHandler handler, int priority, Action? onDisabled = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentException.ThrowIfNullOrEmpty(tapName);
        ArgumentNullException.ThrowIfNull(handler);
        var mod = HooksGate.RequireMod(api);
        var t = GameFunctionsNative.T;
        if (t == null || t->SubscribeTap == null)
            return Refused(mod, $"{id}#{tapName}", Unavailable);

        if (!TryResolveFunction(id, stableHint, out var info))
            return Refused(mod, $"{id}#{tapName}", $"gameFunctions: unknown function '{id}'");

        uint tapIndex = uint.MaxValue;
        for (uint ti = 0; ti < info.TapCount; ti++)
        {
            if (GameFunctionsNative.TryTapInfo(info.StableId, ti, out var tapInfo) &&
                string.Equals(GameFunctionsNative.ReadCString(tapInfo.Name, 64), tapName, StringComparison.Ordinal))
            {
                tapIndex = ti;
                break;
            }
        }
        if (tapIndex == uint.MaxValue)
            return Refused(mod, $"{id}#{tapName}", $"gameFunctions: unknown tap '{tapName}' on '{id}'");

        var stableId = info.StableId;
        var label = $"{id}#{tapName}";
        HookResult? Attempt(int attempt) => SubscribeTapOnce(api, mod, label, stableId, tapIndex, mode, handler, priority, onDisabled, attempt);
        return Attempt(1) ?? Pend(api, mod, label, Attempt);
    }

    // Attempt `attempt` (1-based) of a tap subscription (see SubscribeEntryOnce).
    private static HookResult? SubscribeTapOnce(string api, ModContext mod, string label, uint stableId, uint tapIndex,
        GameFunctionTapMode mode, GameFunctionTapHandler handler, int priority, Action? onDisabled, int attempt)
    {
        var t = GameFunctionsNative.T;
        if (t == null || t->SubscribeTap == null)
            return Refused(mod, label, Unavailable);
        var owner = OwnerOf(mod);
        var labelBytes = Encoding.UTF8.GetBytes(label);
        lock (HooksGate.Lifecycle)
        {
            HooksGate.RequireOpen(api, mod);
            var inFlight = HooksGate.Current(mod).InFlight;
            var cookie = Interlocked.Increment(ref _nextCookie);
            var install = Interlocked.Increment(ref _nextInstall);
            var reg = new TapReg(handler, mod, inFlight, cookie, install, onDisabled);
            TapSubs[cookie] = reg;

            ulong native = 0;
            int rc;
            fixed (byte* lp = labelBytes)
            {
                var desc = new GameFunctionsNative.TapDescRaw
                {
                    Size = (uint)sizeof(GameFunctionsNative.TapDescRaw),
                    FuncId = stableId,
                    TapIndex = tapIndex,
                    Mode = (uint)mode,
                    Priority = priority,
                    Flags = GameFunctionsNative.SubChecked | GameFunctionsNative.SubAdvancedMod,
                    Label = new GameFunctionsNative.StrRaw { Ptr = lp, Len = (nuint)labelBytes.Length },
                    OnDisabled = &DisabledDispatch,
                };
                rc = t->SubscribeTap(owner, &desc, &TapDispatch, (void*)(nint)cookie, &native);
            }
            if (rc != GameFunctionsNative.Ok)
            {
                TapSubs.TryRemove(KeyValuePair.Create(cookie, reg));
                return rc == HooksNative.Unchecked ? Unchecked(mod, label, attempt) : Refused(mod, label, FormatRefusal(label, rc));
            }
            reg.Native = native;
            if (!mod.Alive || mod.Unloading)
            {
                TapSubs.TryRemove(KeyValuePair.Create(cookie, reg));
                if (t->Unsubscribe != null && native != 0) t->Unsubscribe(native);
                HooksGate.Untrack(mod);
                throw !mod.Alive ? HooksGate.Retired(api, mod) : HooksGate.Unloading(api, mod);
            }
            mod.Log.Info($"hooks: gameFunctions tap {mode} on {label} (priority {priority})");
            return new HookResult(true, null, new HookHandle(cookie, native, install, isGameFunction: true));
        }
    }

    private const string Unavailable = "gameFunctions: kiln.gate.functions is unavailable on this build";

    // KILN_HOOKS_ERR_UNCHECKED: kiln.hooks could not check every thread before writing the function's (or tap's) first
    // hook, so nothing was written and a later attempt may succeed. Like a typed hook (TypedHooks.InstallNow): null
    // (try again at a later safe tick) while attempts are left, then refused once.
    private static HookResult? Unchecked(ModContext mod, string target, int attempt)
    {
        if (attempt < TypedHooks.CheckedInstallAttempts)
        {
            mod.Log.Info($"hooks: gameFunctions {target}: kiln.hooks could not check every thread before writing its " +
                         $"first hook (nothing was written); trying again at the next safe tick (attempt {attempt} of {TypedHooks.CheckedInstallAttempts})");
            return null;
        }
        return Refused(mod, target, $"kiln.hooks could not check every thread before writing the first hook on " +
            $"{target} in {TypedHooks.CheckedInstallAttempts} attempts at safe ticks; nothing was written (kiln.log names the threads)");
    }

    // A subscription that kiln.hooks could not install yet: accepted now (Ok, Pending), tried again at later safe ticks
    // (TypedHooks' installation turns), completed on its handle. Attempt 1 was made already.
    private static HookResult Pend(string api, ModContext mod, string target, Func<int, HookResult?> attempt)
    {
        lock (HooksGate.Lifecycle)
        {
            HooksGate.RequireOpen(api, mod);
            var pending = HookHandle.NewPending();
            HooksGate.Track(mod);
            if (!mod.TryOnRetiring(pending.Remove)) throw HooksGate.Retired(api, mod);
            var attempts = 1;
            void InstallPending()
            {
                if (!mod.Alive || pending.State == HookRegistrationState.Removed) return;
                if (!TypedHooks.TakeSafeInstallTurn()) { mod.Scheduler.Post(InstallPending); return; }  // a later safe tick
                try
                {
                    var result = attempt(++attempts);
                    if (result == null) { mod.Scheduler.Post(InstallPending); return; }  // the next safe tick
                    pending.Complete(result);
                }
                catch (Exception e) { pending.Complete(Refused(mod, target, e.Message)); }
            }
            mod.Scheduler.Post(InstallPending);
            // Retirement can take its cleanup list before Track attaches the first callback.
            if (!mod.Alive || mod.Unloading)
            {
                pending.Remove();
                HooksGate.Untrack(mod);
                throw !mod.Alive ? HooksGate.Retired(api, mod) : HooksGate.Unloading(api, mod);
            }
            return new HookResult(true, null, pending);
        }
    }

    // ---- Unmanaged reverse P/Invoke trampolines ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void EntryDispatch(GameFunctionsNative.CallRaw* call, void* user)
    {
        EntryReg? reg = null;
        var frame = call != null ? call->Frame : null;
        var key = (long)user;
        EntryCallState entryState = default;
        uint prevFlags = call != null ? call->Flags : 0;
        HooksNative.CallFrame savedFrame = frame != null ? *frame : default;
        var haveSaved = false;
        try
        {
            if (call == null || frame == null || !EntrySubs.TryGetValue(key, out reg))
            {
                FailOpenOverride(call);
                return;
            }
            var box = reg.InFlight;
            var failOpen = false;
            Interlocked.Increment(ref box.Value);
            try
            {
                using var admission = ModAttribution.Admit(reg.Mod);
                if (admission.Refused || !EntrySubs.TryGetValue(key, out var again) || !ReferenceEquals(again, reg) ||
                    !reg.Mod.Alive || reg.Mod.Unloading)
                {
                    failOpen = true;
                }
                else
                {
                    haveSaved = true;
                    var outer = ModAttribution.Capture();
                    outer.SwitchTo(reg.Mod);
                    try
                    {
                        var managed = new GameFunctionCall(call, &entryState);
                        reg.Handler(ref managed);
                    }
                    finally
                    {
                        outer.Restore();
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref box.Value);
            }
            if (failOpen)
                FailOpenOverride(call);
        }
        catch (Exception e)
        {
            Hooks.ReportFault(reg, "game function", e);
            if (call != null && frame != null && haveSaved && reg is not null)
            {
                switch (reg.Phase)
                {
                    case GameFunctionPhase.Before:
                        call->Flags = prevFlags;
                        Unsafe.CopyBlockUnaligned(frame->Gpr, savedFrame.Gpr, 4 * sizeof(ulong));
                        Unsafe.CopyBlockUnaligned(frame->Xmm, savedFrame.Xmm, 64);
                        if (entryState.StackSavedMask != 0 && frame->Stack != null)
                        {
                            for (var si = 0; si < 16; si++)
                            {
                                if ((entryState.StackSavedMask & (1u << si)) != 0)
                                    frame->Stack[si] = entryState.SavedStack[si];
                            }
                        }
                        frame->Rax = savedFrame.Rax;
                        Unsafe.CopyBlockUnaligned(frame->Xmm0R, savedFrame.Xmm0R, 16);
                        break;
                    case GameFunctionPhase.After:
                        frame->Rax = savedFrame.Rax;
                        Unsafe.CopyBlockUnaligned(frame->Xmm0R, savedFrame.Xmm0R, 16);
                        break;
                    case GameFunctionPhase.Override:
                        if (entryState.OrigCalled != 0)
                        {
                            frame->Rax = entryState.OrigRax;
                            Unsafe.CopyBlockUnaligned(frame->Xmm0R, entryState.OrigXmm0R, 16);
                        }
                        else
                        {
                            call->Flags = prevFlags;
                            FailOpenOverride(call);
                        }
                        break;
                }
            }
            else if (reg is { Phase: GameFunctionPhase.Override })
            {
                FailOpenOverride(call);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TapDispatch(HooksNative.RegsRaw* regs, nuint caller, void* user)
    {
        TapReg? reg = null;
        if (regs == null) return;
        var saved = *regs;
        var key = (long)user;
        try
        {
            if (!TapSubs.TryGetValue(key, out reg)) return;
            var box = reg.InFlight;
            Interlocked.Increment(ref box.Value);
            try
            {
                if (!TapSubs.TryGetValue(key, out var again) || !ReferenceEquals(again, reg) ||
                    !reg.Mod.Alive || reg.Mod.Unloading)
                    return;
                using var admission = ModAttribution.Admit(reg.Mod);
                if (admission.Refused) return;
                var outer = ModAttribution.Capture();
                outer.SwitchTo(reg.Mod);
                try { reg.Handler(ref Unsafe.AsRef<Registers>(regs), caller); }
                finally { outer.Restore(); }
            }
            finally
            {
                Interlocked.Decrement(ref box.Value);
            }
        }
        catch (Exception e)
        {
            *regs = saved;
            Hooks.ReportFault(reg, "game function tap", e);
        }
    }

    // kiln.gate.functions switched the subscription off after a native fault (its own or a grouped partner's): the
    // mod's onDisabled, once, as that mod. Never for an unsubscribe or a revoke (native never calls it then).
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DisabledDispatch(ulong handle, void* user)
    {
        Hooks.Reg? reg = null;
        try
        {
            var key = (long)user;
            Action? cb = null;
            if (EntrySubs.TryGetValue(key, out var e) && (e.Native == 0 || e.Native == handle))
            {
                reg = e;
                EntrySubs.TryRemove(KeyValuePair.Create(key, e));
                cb = Interlocked.Exchange(ref e.OnDisabled, null);
            }
            else if (TapSubs.TryGetValue(key, out var tp) && (tp.Native == 0 || tp.Native == handle))
            {
                reg = tp;
                TapSubs.TryRemove(KeyValuePair.Create(key, tp));
                cb = Interlocked.Exchange(ref tp.OnDisabled, null);
            }
            if (reg is null || cb is null || !reg.Mod.Alive || reg.Mod.Unloading) return;
            var box = reg.InFlight;
            Interlocked.Increment(ref box.Value);
            try
            {
                if (!reg.Mod.Alive || reg.Mod.Unloading) return;
                using var admission = ModAttribution.Admit(reg.Mod);
                if (admission.Refused) return;
                var outer = ModAttribution.Capture();
                outer.SwitchTo(reg.Mod);
                try { cb(); }
                finally { outer.Restore(); }
            }
            finally
            {
                Interlocked.Decrement(ref box.Value);
            }
        }
        catch (Exception ex)
        {
            Hooks.ReportFault(reg, "game function on-disabled", ex);
        }
    }

    private static void FailOpenOverride(GameFunctionsNative.CallRaw* call)
    {
        if (call == null) return;
        if ((call->Flags & GameFunctionsNative.CallOrigCalled) != 0) return;
        if ((call->Flags & GameFunctionsNative.CallOverridden) == 0) return;
        var t = GameFunctionsNative.T;
        if (t != null && t->CallOriginal != null) t->CallOriginal(call);
    }

    // ---- Removal & unload cleanup ----

    internal static void Remove(HookHandle handle, ref long cookie)
    {
        var c = Interlocked.Exchange(ref cookie, 0);
        var native = Interlocked.Exchange(ref handle.Native, 0);
        if (c == 0 && native == 0) return;
        if (c != 0)
        {
            if (EntrySubs.TryGetValue(c, out var e) && e.Install == handle.Install)
                EntrySubs.TryRemove(KeyValuePair.Create(c, e));
            else if (TapSubs.TryGetValue(c, out var tap) && tap.Install == handle.Install)
                TapSubs.TryRemove(KeyValuePair.Create(c, tap));
        }
        var t = GameFunctionsNative.T;
        if (native != 0 && t != null && t->Unsubscribe != null)
            t->Unsubscribe(native);
    }

    internal static void Forget(ModContext mod)
    {
        lock (HooksGate.Lifecycle) ForgetLocked(mod);
    }

    private static void ForgetLocked(ModContext mod)
    {
        var gone = new List<ulong>();
        foreach (var kv in EntrySubs)
            if (kv.Value.Mod == mod && EntrySubs.TryRemove(kv) && kv.Value.Native != 0) gone.Add(kv.Value.Native);
        foreach (var kv in TapSubs)
            if (kv.Value.Mod == mod && TapSubs.TryRemove(kv) && kv.Value.Native != 0) gone.Add(kv.Value.Native);
        var t = GameFunctionsNative.T;
        if (t != null && t->Unsubscribe != null)
        {
            foreach (var h in gone) t->Unsubscribe(h);
        }
    }

    // ---- Helpers ----

    internal static ulong OwnerOf(ModContext mod) => mod.Owner != 0 ? mod.Owner : HookCookies.Owner(mod);

    private static string ResolveEntryId(GameFunctionsNative.InfoRaw* p)
    {
        var inlineId = GameFunctionsNative.ReadCString(p->Id, 96);
        if ((p->Flags & GameFunctionsNative.InfoIdOmitted) != 0 ||
            ((p->Flags & GameFunctionsNative.InfoDynamic) != 0 && inlineId.Length == 0))
        {
            return LibraryGameCatalog.TryReadEntryText(p->StableId, LibraryGameTextField.Id, out var fullId)
                ? fullId
                : "";
        }
        return inlineId;
    }

    private static bool TryResolveFunction(string id, uint stableHint, out GameFunctionsNative.InfoRaw info)
    {
        if (stableHint != 0 && GameFunctionsNative.TryInfo(stableHint, out info))
        {
            fixed (GameFunctionsNative.InfoRaw* p = &info)
            {
                var actualId = ResolveEntryId(p);
                if (actualId.Length > 0 && string.Equals(actualId, id, StringComparison.Ordinal))
                    return true;
            }
        }
        return GameFunctionsNative.TryFind(id, out info);
    }

    private static string FormatRefusal(string target, int rc) => rc == GameFunctionsNative.ErrStabilityDenied
        ? $"gameFunctions: stability denied for '{target}' ({GameFunctionsNative.Describe(rc)})"
        : $"gameFunctions: '{target}' refused ({GameFunctionsNative.Describe(rc)})";

    private static HookResult Refused(ModContext mod, string target, string reason)
    {
        mod.Log.Warn($"hooks: {target} refused: {reason}");
        try
        {
            if (Events.HasSubscribers<HookRefusedEvent>())
            {
                var ev = new HookRefusedEvent(mod.Info.Id, target, reason);
                if (Game.IsTickThread) Events.Post(ev);
                else Events.Enqueue(ev);
            }
        }
        catch (Exception)
        {
            // Never fail refusal reporting if event bus queue is full or subscriber faults.
        }
        return new HookResult(false, reason, null);
    }

    private static GameFunctionInfo ToInfo(ref GameFunctionsNative.InfoRaw raw)
    {
        fixed (GameFunctionsNative.InfoRaw* p = &raw)
        {
            var id = ResolveEntryId(p);
            var symbol = GameFunctionsNative.ReadCString(p->Symbol, 96);
            var cap = GameFunctionsNative.ReadCString(p->Capability, 64);
            var dn = (p->Flags & GameFunctionsNative.InfoDynamic) != 0 &&
                LibraryGameCatalog.TryReadEntryText(p->StableId, LibraryGameTextField.DisplayName, out var fullDn) &&
                fullDn.Length > 0
                ? fullDn
                : GameFunctionsNative.ReadCString(p->DisplayName, 96);
            if (dn.Length == 0 && id.Length > 0) dn = DisplayNames.FromKilnName(id);
            var state = (GameFunctionState)p->State;
            var resolved = p->Address != 0 || state is GameFunctionState.Resolved or GameFunctionState.Hooked;
            return new GameFunctionInfo(
                id,
                p->StableId,
                symbol,
                dn,
                cap,
                (GameFunctionSide)p->Side,
                (GameFunctionThread)p->Thread,
                (GameFunctionStability)p->Stability,
                (GameFunctionModes)p->Modes,
                (int)p->TapCount,
                state,
                (int)p->SubscriberCount,
                (int)p->OverrideCount,
                (int)p->ConflictCount,
                resolved);
        }
    }

    private static GameFunctionTapInfo ToTapInfo(ref GameFunctionsNative.TapInfoRaw raw)
    {
        fixed (GameFunctionsNative.TapInfoRaw* p = &raw)
        {
            var name = GameFunctionsNative.ReadCString(p->Name, 64);
            var symbol = GameFunctionsNative.ReadCString(p->Symbol, 96);
            var cap = GameFunctionsNative.ReadCString(p->Capability, 64);
            var state = (GameFunctionState)p->State;
            var resolved = p->Address != 0 || state is GameFunctionState.Resolved or GameFunctionState.Hooked;
            return new GameFunctionTapInfo(
                p->FuncId,
                (int)p->TapIndex,
                name,
                symbol,
                cap,
                (GameFunctionTapMode)p->Mode,
                p->Checked != 0,
                state,
                (int)p->SubscriberCount,
                p->ReadMask,
                p->WriteMask,
                resolved);
        }
    }

    private static string GetStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
