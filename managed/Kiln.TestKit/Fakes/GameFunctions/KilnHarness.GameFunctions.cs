// SPDX-License-Identifier: MIT
// Offline TestKit facade for kiln.gate.functions (KilnHarness.GameFunctions): installs one in-memory fake backing both
// Kiln.Hooks' GameFunctions and Kiln.Registry's Registries.GameFunctions, cleaned up on KilnHarness.Dispose().
#pragma warning disable KILNX031
using Kiln.Registry;

namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessGameFunctions? _gameFunctions;

    /// <summary>The fake of <c>kiln.gate.functions</c> (created and installed on first use, gone with the harness):
    /// seeds cataloged game functions and mid-function taps for both <see cref="Kiln.GameFunctions"/> and
    /// <see cref="Registries.GameFunctions"/>.</summary>
    public HarnessGameFunctions GameFunctions => _gameFunctions ??= new HarnessGameFunctions(this);

    internal HarnessGameFunctions? GameFunctionsIfUsed => _gameFunctions;
}

/// <summary>Offline scripting, dispatch, and conflict inspection facade for <c>kiln.gate.functions</c> inside
/// <see cref="KilnHarness"/>.</summary>
public sealed unsafe class HarnessGameFunctions
{
    private readonly KitGameFunctions _fake = new();

    internal HarnessGameFunctions(KilnHarness kiln)
    {
        _ = kiln;
        GameFunctionsView.Override = _fake;
        GameFunctionsNative.UseForTests(_fake.TablePtr);
    }

    internal void End()
    {
        try
        {
            _fake.End();
        }
        finally
        {
            if (ReferenceEquals(GameFunctionsView.Override, _fake))
                GameFunctionsView.Override = null;
            GameFunctionsNative.UseForTests(null);
        }
    }

    /// <summary>Seeds a cataloged game function into the offline fake registry.</summary>
    /// <param name="id">Canonical Kiln function identifier (for example <c>"combat.applyDamage"</c>).</param>
    /// <param name="stability">Access and stability tier (default <see cref="GameFunctionStability.Advanced"/>).</param>
    /// <param name="modes">Allowed entry hook and direct-call modes (default all modes).</param>
    /// <param name="symbol">Optional sigdb symbol name; defaults to <paramref name="id"/> with dots replaced by slashes.</param>
    /// <param name="displayName">Optional human-readable name; derived from <paramref name="id"/> when omitted.</param>
    /// <param name="side">Process side where the function exists (default <see cref="GameFunctionSide.Both"/>).</param>
    /// <param name="thread">Expected execution thread (default <see cref="GameFunctionThread.Any"/>).</param>
    /// <param name="capability">Optional capability row name.</param>
    /// <param name="state">Initial runtime state (default <see cref="GameFunctionState.Resolved"/>). As in the game,
    /// <see cref="GameFunctionState.Unresolved"/> (no address in this build) and <see cref="GameFunctionState.Unavailable"/>
    /// (its capability off) refuse the first hook and every direct call.</param>
    /// <param name="stableId">Optional stable numeric id; auto-assigned when 0.</param>
    /// <returns>This facade for fluent chaining.</returns>
    public HarnessGameFunctions Add(
        string id,
        GameFunctionStability stability = GameFunctionStability.Advanced,
        GameFunctionModes modes = GameFunctionModes.Call | GameFunctionModes.Observe | GameFunctionModes.Before |
                                  GameFunctionModes.After | GameFunctionModes.Cancel | GameFunctionModes.Override,
        string? symbol = null,
        string? displayName = null,
        GameFunctionSide side = GameFunctionSide.Both,
        GameFunctionThread thread = GameFunctionThread.Any,
        string capability = "",
        GameFunctionState state = GameFunctionState.Resolved,
        uint stableId = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        _fake.Add(id, stability, modes, symbol, displayName, side, thread, capability, state, stableId);
        return this;
    }

    /// <summary>Seeds a mid-function register tap on an already-seeded game function.</summary>
    /// <param name="functionId">Canonical id of the parent game function.</param>
    /// <param name="tapName">Declared tap name.</param>
    /// <param name="mode">Maximum mode allowed on this tap (default <see cref="GameFunctionTapMode.Observe"/>).</param>
    /// <param name="readMask">Bitmask of readable registers.</param>
    /// <param name="writeMask">Bitmask of writable registers enforced for <see cref="GameFunctionTapMode.Modify"/>.</param>
    /// <param name="symbol">Optional sigdb symbol name.</param>
    /// <param name="capability">Optional capability row override (defaults to the parent function's capability).</param>
    /// <param name="checkInstall">True when checked hook installation is required.</param>
    /// <returns>This facade for fluent chaining.</returns>
    public HarnessGameFunctions AddTap(
        string functionId,
        string tapName,
        GameFunctionTapMode mode = GameFunctionTapMode.Observe,
        ulong readMask = ulong.MaxValue,
        ulong writeMask = 0,
        string? symbol = null,
        string capability = "",
        bool checkInstall = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(functionId);
        ArgumentException.ThrowIfNullOrEmpty(tapName);
        _fake.AddTap(functionId, tapName, mode, readMask, writeMask, symbol, capability, checkInstall);
        return this;
    }

    /// <summary>Sets or clears the default original / direct-call handler for a seeded game function.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="handler">Managed stand-in invoked for direct calls or when no override cancels the original; null to clear.</param>
    /// <returns>This facade for fluent chaining.</returns>
    public HarnessGameFunctions SetCallHandler(string id, Func<long[], long>? handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        _fake.SetCallHandler(id, handler);
        return this;
    }

    /// <summary>Returns the count of active entry subscribers on <paramref name="id"/>.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <returns>Number of active entry subscribers.</returns>
    public int SubscriberCount(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return _fake.SubscriberCount(id);
    }

    /// <summary>Returns the count of active override subscribers on <paramref name="id"/>.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <returns>Number of active override subscribers.</returns>
    public int OverrideCount(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return _fake.OverrideCount(id);
    }

    /// <summary>Returns all active override conflicts currently recorded in the fake.</summary>
    /// <returns>Active override conflicts.</returns>
    public IReadOnlyList<GameFunctionConflict> Conflicts() => global::Kiln.GameFunctions.Conflicts();

    /// <summary>Drives the full entry dispatch chain (<c>Before</c>, winning <c>Override</c> or original, <c>After</c>,
    /// and <c>Observe</c>) on <paramref name="id"/>.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="original">Optional original-function stand-in for this invocation (overrides <see cref="SetCallHandler"/>).</param>
    /// <param name="args">Integer arguments placed into Win64 argument positions 0..19.</param>
    /// <returns>The resulting integer return value (<c>rax</c>).</returns>
    public long Invoke(string id, Func<long[], long>? original, params long[] args)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(args);
        return _fake.DispatchEntry(id, original, args, 0);
    }

    /// <summary>Drives the full entry dispatch chain on <paramref name="id"/> using its configured call handler.</summary>
    /// <param name="id">Canonical Kiln function identifier.</param>
    /// <param name="args">Integer arguments placed into Win64 argument positions 0..19.</param>
    /// <returns>The resulting integer return value (<c>rax</c>).</returns>
    public long Invoke(string id, params long[] args) => Invoke(id, null, args);

    /// <summary>Drives all active tap subscribers on (<paramref name="functionId"/>, <paramref name="tapName"/>),
    /// enforcing the tap's write mask.</summary>
    /// <param name="functionId">Canonical id of the parent game function.</param>
    /// <param name="tapName">Declared tap name.</param>
    /// <param name="initial">Initial register snapshot passed to the tap chain.</param>
    /// <param name="caller">Simulated caller return address.</param>
    /// <returns>The resulting register snapshot after all tap subscribers finish.</returns>
    public Registers TriggerTap(string functionId, string tapName, Registers initial = default, nuint caller = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(functionId);
        ArgumentException.ThrowIfNullOrEmpty(tapName);
        return _fake.DispatchTap(functionId, tapName, initial, caller);
    }
}
