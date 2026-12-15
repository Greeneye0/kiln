// SPDX-License-Identifier: MIT
namespace Kiln;

using static LibraryEffectStatus;

internal sealed partial class LibrarySavedDomain
{
    // This object never goes into the save. A lost permit cannot be re-created by
    // replaying a request or loading an existing intent, even in the same process.
    internal sealed class Permit(LibraryEffect effect, ModContext caller)
    {
        internal readonly LibraryEffect Effect = effect;
        private readonly WeakReference<ModContext> _caller = new(caller);
        internal bool Active => Live(_caller);
    }
    private Permit? _permit;

    private static string IntentKey(LibraryRequest request) => LibraryProvenance.Intent + request.Transaction;
    private static string ReceiptKey(LibraryRequest request) => Receipt + request.Transaction;

    private LibraryEffectStatus? Existing(LibraryRequest request, out LibraryEffect? receipt)
    {
        receipt = null;
        if (!Valid(request) || _evidence == null || Bundle is not { } bundle) return Refused;
        if (bundle.Keys.TryGetValue(IntentKey(request), out var slot))
        {
            if (Parse<Reservation>(slot.Json) is not { } reserved || !Local(reserved.Effect)) return Indeterminate;
            return request != reserved.Effect.Request ? Conflict : Indeterminate;
        }
        if (!bundle.Keys.TryGetValue(ReceiptKey(request), out slot)) return null;
        if (Parse<LibraryEffect>(slot.Json) is not { } effect || !Local(effect)) return Indeterminate;
        if (request != effect.Request) return Conflict;
        if (Inspect(out _, out _) != LibrarySaveStatus.Current) return Indeterminate;
        receipt = effect;
        return Confirmed;
    }

    internal LibraryEffectStatus Status(LibraryRequest request, out LibraryEffect? receipt) =>
        Existing(request, out receipt) ?? Indeterminate;

    internal LibraryEffectStatus Reserve(ModContext caller, LibrarySchema schema, LibraryRequest request,
        ReadOnlySpan<byte> replacement, out Permit? permit)
    {
        permit = null;
        if (caller is not { Alive: true, Unloading: false } || request == null || caller.Info.Id != request.Caller) return Refused;
        if (Existing(request, out _) is { } status) return status;
        if (replacement.Length > MaxPayload || _store.LibraryMigrations.Contains(Scope) ||
            Inspect(out var row, out var pair) != LibrarySaveStatus.Current || row!.Schema != schema ||
            row.Count >= ReceiptLimit || !caller.Alive || caller.Unloading || !Active) return Refused;
        var bundle = Bundle!;
        var effect = new LibraryEffect(_world, _owner, _name, row.Count + 1, request, pair.Revision, pair.Unix,
            Hash(bundle.Keys[State].Json!), BytesDigest(replacement));
        bundle.Keys.Add(IntentKey(request), Encoded(new Reservation(effect, replacement.ToArray())));
        permit = _permit = new(effect, caller);
        return Pending;
    }

    internal LibraryEffectStatus Apply(Permit permit, Action<LibraryEffect> grant)
    {
        if (permit == null || _permit != permit || !permit.Active || grant == null || _evidence == null || Bundle is not { } bundle ||
            bundle.Keys.ContainsKey(LibraryProvenance.Hold) || bundle.Keys.ContainsKey(Candidate) ||
            Decode(bundle.Keys.GetValueOrDefault(State)?.Json) is not { } row ||
            !Inventory(bundle, row, out var receipts, out var reservation) || reservation?.Effect != permit.Effect)
            return Refused;
        if (_store.ConfirmLibraryBundle(bundle) is not { } pair || pair.Revision <= permit.Effect.Revision) return Pending;
        if (!Proven(bundle, pair, receipts)) return Indeterminate;
        // World verification crosses a host service boundary. Recheck both
        // participants before consuming the only permission to enter the effect.
        if (!Active || !permit.Active || Interlocked.CompareExchange(ref _permit, null, permit) != permit) return Refused;
        try { grant(permit.Effect); }
        catch (Exception) { return Indeterminate; } // The action may already have happened.
        if (!permit.Active || Bundle != bundle || !bundle.Keys.ContainsKey(IntentKey(permit.Effect.Request))) return Indeterminate;
        bundle.Keys[Candidate] = Encoded(permit.Effect);
        return Pending;
    }

    private bool Original(WorldStore.Bundle bundle, LibraryEffect effect, WorldStore.Header pair)
    {
        if (!bundle.Keys.TryGetValue(LibraryProvenance.Hold, out var hold)) return true;
        var source = Parse<LibraryProvenance.Recovery>(hold.Json);
        if (source == null || source.World != _world || source.Operations is not [var transaction] ||
            transaction != effect.Request.Transaction || source.Digest != LibraryProvenance.Digest(bundle) ||
            source.Revision <= effect.Revision || source.ExpectedRevision > pair.Revision || source.ExpectedUnix == 0)
            return false;
        return source.Match switch
        {
            nameof(DataMatch.Older) => source.Revision < source.ExpectedRevision && source.Unix != 0,
            nameof(DataMatch.Staged) => source.Revision == source.ExpectedRevision,
            _ => false,
        };
    }

    // Explicit post-save reconciliation can recover an effect even when its candidate
    // receipt was lost. Never replay the callback. The new receipt is itself pending
    // until a subsequent world and sidecar confirmation includes the transition.
    internal LibraryEffectStatus Reconcile(LibraryRequest request)
    {
        if (Existing(request, out _) is not { } existing) return Refused;
        if (existing != Indeterminate) return existing;
        if (Bundle is not { } bundle || _store.LibraryMigrations.Contains(Scope) ||
            Decode(bundle.Keys.GetValueOrDefault(State)?.Json) is not { } record ||
            !Inventory(bundle, record, out var receipts, out var intent) || intent == null ||
            intent.Effect.Request != request || _store.ConfirmLibraryBundle(bundle) is not { } pair ||
            !Original(bundle, intent.Effect, pair) || !Proven(bundle, pair, [.. receipts, intent.Effect]))
            return Indeterminate;
        var next = record with
        {
            Count = record.Count + 1, History = Extend(record.History, intent.Effect),
            Data = record.Data with { Bytes = intent.Replacement },
        };
        var staged = Encoded(next);
        var receipt = Encoded(intent.Effect);
        _permit = null;
        bundle.Keys[PreviousEffect] = bundle.Keys[State];
        bundle.Keys[State] = staged;
        bundle.Keys[ReceiptKey(request)] = receipt;
        bundle.Keys.Remove(IntentKey(request));
        bundle.Keys.Remove(Candidate);
        bundle.Keys.Remove(LibraryProvenance.Hold);
        return Pending;
    }
}
