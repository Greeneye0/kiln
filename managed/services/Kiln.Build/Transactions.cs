// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>An explicit group of Build calls (cells, shapes, props and pastes) recorded as one edit. Pass
/// <see cref="Options"/> to each call, or set its Transaction option. Dispose commits even a partially executed scope;
/// this is not an automatic rollback on exception. Since 0.2.0-dev.32.16.</summary>
public sealed class BuildTransaction : IDisposable
{
    private readonly JournalEntry _entry;
    private readonly string _caller;
    // The mod whose unload closes it: the one that opened it, also from an await that had no mod on its thread.
    private readonly ModContext? _mod;
    private readonly long _session = Lifecycle.ServerSession;
    private bool _closed, _sealed, _committing;
    // What a late call gets (Kiln 1.0, services/README.md "Late calls"): no edit joins it, no member of it throws.
    private readonly bool _inert;
    internal bool IsInert => _inert;
    private readonly bool _jobOwned;
    private int _pendingWater, _cutWaitingWater;
    private bool _retiring;
    internal bool PendingWater => _pendingWater != 0;
    internal WaterLease HoldWater(bool canDeferCommit = false)
    {
        _pendingWater++;
        return new WaterLease(this, canDeferCommit);
    }
    internal sealed class WaterLease(BuildTransaction transaction, bool canDeferCommit) : IDisposable
    {
        private bool _disposed, _canDefer = canDeferCommit, _inCutWait;
        internal void Validate(BuildOptions options) => transaction.ValidateHeld(options);
        internal void MarkOtherWait() => _canDefer = false;
        internal CutWaitScope CutWait() => _canDefer && !_inCutWait ? new(this) : default;
        private void EnterCutWait() { _inCutWait = true; transaction._cutWaitingWater++; }
        private void LeaveCutWait() { if (!_inCutWait) return; _inCutWait = false; transaction._cutWaitingWater--; }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            LeaveCutWait();
            if (--transaction._pendingWater == 0 && (transaction._retiring || transaction._committing))
            {
                if (Lifecycle.ServerSession == transaction._session
                    && Lifecycle.Phase is not (ServerPhase.Stopping or ServerPhase.Idle))
                    transaction.Close();
                else transaction.Abandon();
            }
        }
        internal readonly struct CutWaitScope : IDisposable
        {
            private readonly WaterLease? _lease;
            internal CutWaitScope(WaterLease lease) { _lease = lease; lease.EnterCutWait(); }
            public void Dispose() => _lease?.LeaveCutWait();
        }
    }
    internal BuildTransaction(BuildOptions options, ModContext? mod, bool jobOwned = false)
    {
        Check(options);
        _caller = Build.Caller;
        _jobOwned = jobOwned;
        _mod = mod;
        _entry = new(BuildEditKind.Transaction, Journal.OwnerOf(options)) { Label = options.Label ?? "transaction" };
        Options = Joined(options);
        if (!jobOwned) _mod?.TryOnRetiring(Retire);
        JournalStates.Opened(this);
    }
    private BuildTransaction(BuildOptions options, bool jobOwned)
    {
        _inert = true;
        _jobOwned = jobOwned;
        _caller = Build.Caller;
        _entry = new(BuildEditKind.Transaction, Journal.OwnerOf(options)) { Label = options.Label ?? "transaction" };
        Options = Joined(options);
    }
    /// <summary>A late call's transaction: its <see cref="Options"/> make every Build call answer "canceled".</summary>
    internal static BuildTransaction Inert(BuildOptions? options, bool jobOwned = false) =>
        new(options ?? BuildOptions.Default, jobOwned);
    /// <summary>The checks the options of a new transaction must pass.</summary>
    internal static void Check(BuildOptions options)
    {
        if (options.Transaction is not null) throw new ArgumentException("a transaction cannot contain another transaction", nameof(options));
        if (!options.Journal) throw new ArgumentException("transactions require journaling", nameof(options));
    }
    private BuildOptions Joined(BuildOptions options) => new() { Actor = options.Actor, Flags = options.Flags, Label = options.Label,
        LoadTimeout = options.LoadTimeout, KeepFilledContainers = options.KeepFilledContainers, Transaction = this };
    /// <summary>Options carrying this transaction and the original actor, flags, label, timeout and
    /// <see cref="BuildOptions.KeepFilledContainers"/> (since 0.2.0-dev.32.18).</summary>
    public BuildOptions Options { get; }
    /// <summary>The journal owner.</summary>
    public string Owner => _entry.Owner;
    /// <summary>Never-null label for a UI.</summary>
    public string DisplayName => _entry.Label;
    /// <summary>The journal id after commit (0 for an empty/uncommitted transaction).</summary>
    public long JournalId => _entry.Id;
    internal JournalEntry Entry => _entry;
    internal void Validate(BuildOptions options)
    {
        if (_inert) return;
        if (_closed || _committing) throw new InvalidOperationException("the build transaction has already committed");
        ValidateHeld(options);
    }
    internal void ValidateHeld(BuildOptions options)
    {
        if (_inert) return;
        if (_closed) throw new InvalidOperationException("the build transaction has already committed");
        if (_sealed) throw new InvalidOperationException("the build job is canceling or rolling back; no more edits can join it");
        if (_caller != Build.Caller || Journal.OwnerOf(options) != Owner)
            throw new InvalidOperationException("the build transaction belongs to another caller or actor");
        if (!options.Journal) throw new ArgumentException("a transaction requires Journal=true", nameof(options));
    }
    internal void Append(JournalEntry entry)
    {
        if (_inert) return;
        if (_closed) throw new InvalidOperationException("the build transaction has already committed");
        _entry.Append(entry);
    }
    /// <summary>Closes the group and records one history entry; idempotent. Tick thread.</summary>
    [TickThreadOnly]
    public long Commit()
    {
        if (_inert) return 0;
        Services.RequireTickThread("BuildTransaction.Commit");
        if (_closed || _committing) return JournalId;
        if (_jobOwned) throw new InvalidOperationException("the build job controls this transaction; await its Completed task instead");
        if (PendingWater)
        {
            // Since 1.0: Fill/Pour can yield solely to wait out a fresh cut (or ask again after one) where
            // 0.2.0-dev.33.28 finished in one step. Finish committing once those edits end so older mods that did not
            // await before Commit/Dispose keep working.
            if (_cutWaitingWater == _pendingWater)
            {
                Validate(Options);
                _committing = true;
                return 0;
            }
            throw new InvalidOperationException("await the transaction's water edits before committing it");
        }
        Validate(Options);
        return Close();
    }
    private long Close()
    {
        _closed = true;
        JournalStates.Closed(this);
        if (_mod is not null) _mod.Retiring -= Retire;
        return _entry.HasContent ? Journal.Commit(_entry, _entry.Label) : 0;
    }
    private void Retire()
    {
        if (_closed) return;
        _retiring = true; _sealed = true;
        if (!PendingWater) Close();
    }
    internal void Seal() => _sealed = true;
    internal long FinishJob(bool retain)
    {
        if (_closed) return JournalId;
        if (retain) return Close();
        Abandon();
        return 0;
    }
    internal void Abandon()
    {
        _closed = true;
        JournalStates.Closed(this);
        if (_mod is not null) _mod.Retiring -= Retire;
    }
    /// <summary>Commits the group. Tick thread.</summary>
    [TickThreadOnly]
    public void Dispose() => Commit();
}

public static partial class Build
{
    /// <summary>Whether the managed transaction/redo API is present (kiln.build must also support the underlying edits).
    /// Since 0.2.0-dev.32.16.</summary>
    [AnyThread]
    [CapabilityGuard("build.transactions")]
    public static bool TransactionsAvailable { get { Rows.Ensure(); return Available; } }
    /// <summary>Opens an explicit transaction. Existing calls with no Transaction option remain independent edits.
    /// Since 0.2.0-dev.32.16.</summary>
    /// <remarks>A late call (the calling mod has unloaded: its thread, timer or an await that resumed after the unload) opens
    /// nothing: every Build call made with the returned transaction's options answers "canceled". Since 1.0.</remarks>
    [TickThreadOnly, RequiresCapability("build.transactions"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static BuildTransaction BeginTransaction(BuildOptions? options = null)
    {
        if (!ModContext.TryCallerOrRetired("Build.BeginTransaction", Assembly.GetCallingAssembly(), out var mod))
            return BuildTransaction.Inert(options);
        Ensure("Build.BeginTransaction");
        var o = options ?? BuildOptions.Default;
        BuildTransaction.Check(o);
        if (ModContext.LateCall("Build.BeginTransaction", mod)) return BuildTransaction.Inert(o);  // the retired instance
        return new(o, mod);
    }
}
