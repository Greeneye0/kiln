// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text.Json;

namespace Kiln;

// The identities and canonical payload come from trusted admission. This protocol is
// deliberately internal. There is no runtime adapter for unqualified game effects.
internal sealed record LibraryRequest(string Caller, Guid Player, string Transaction, string PayloadDigest)
{
    internal static LibraryRequest Bind(string caller, Guid player, string transaction, ReadOnlySpan<byte> payload) =>
        new(caller, player, transaction, Convert.ToHexStringLower(SHA256.HashData(payload)));
}

internal sealed record LibraryEffect(string World, string Provider, string Domain, int Number, LibraryRequest Request,
    uint Revision, uint Unix, string Before, string Replacement);

internal interface ILibraryEffectProof
{
    string Protocol { get; }
    // Require the complete, ordered set of effects in this world for this domain,
    // including absence of any additional grant. Only a domain-specific reader can
    // supply this. The confirmation step never calls code from the saved provider.
    bool Matches(string file, WorldStore.Header header, string scope, IReadOnlyList<LibraryEffect> expected);
}

internal enum LibraryEffectStatus { Refused, Pending, Conflict, Indeterminate, Confirmed }

internal sealed partial class LibrarySavedDomain
{
    private sealed record Reservation(LibraryEffect Effect, byte[] Replacement);
    private const string Receipt = "receipt.", PreviousEffect = "effect-prior", Candidate = "candidate";
    // No eviction. Refuse growth beyond the proven bounded fixture.
    private const int ReceiptLimit = 128;
    private static readonly string EmptyHistory = Hash("kiln.library.history.1");
    private readonly ILibraryEffectProof? _evidence;

    private static string Extend(string history, LibraryEffect effect) => Hash(history + JsonSerializer.Serialize(effect, Json));
    private static string BytesDigest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool Valid(LibraryRequest? request) => request is not null && Name(request.Caller)
        && request.Player != Guid.Empty && Name(request.Transaction) && Fingerprint(request.PayloadDigest);
    private bool Local(LibraryEffect? effect) => effect is not null && effect.World == _world && effect.Provider == _owner
        && effect.Domain == _name && effect.Number is > 0 and <= ReceiptLimit && effect.Unix != 0 && effect.Revision != 0
        && Valid(effect.Request) && Fingerprint(effect.Before) && Fingerprint(effect.Replacement);

    // Never validate the balance alone. A missing receipt, a truncated set, a changed
    // prior record or an unsupported future slot is evidence to keep, not permission.
    private bool Inventory(WorldStore.Bundle bundle, Document row, out LibraryEffect[] receipts, out Reservation? intent)
    {
        receipts = new LibraryEffect[row.Count];
        intent = null;
        if (row.Protocol != _evidence?.Protocol || bundle.Mod != LibraryProvenance.Authority ||
            bundle.Keys.Count > ReceiptLimit + 7) return false;
        var state = bundle.Keys[State].Json!;
        foreach (var (key, slot) in bundle.Keys)
        {
            if (key is State or Prior or Transition or PreviousEffect or LibraryProvenance.Hold or Candidate) continue;
            if (key.StartsWith(Receipt, StringComparison.Ordinal))
            {
                var entry = Parse<LibraryEffect>(slot.Json);
                if (entry == null || !Local(entry) || key != Receipt + entry.Request.Transaction ||
                    entry.Number > receipts.Length || receipts[entry.Number - 1] != null) return false;
                receipts[entry.Number - 1] = entry;
                continue;
            }
            if (!key.StartsWith(LibraryProvenance.Intent, StringComparison.Ordinal) || intent != null) return false;
            intent = Parse<Reservation>(slot.Json);
            if (intent is not { Replacement.Length: <= MaxPayload } || !Local(intent.Effect) ||
                intent.Effect.Number != row.Count + 1 || key != LibraryProvenance.Intent + intent.Effect.Request.Transaction ||
                bundle.Keys.ContainsKey(Receipt + intent.Effect.Request.Transaction) || intent.Effect.Before != Hash(state) ||
                intent.Effect.Replacement != BytesDigest(intent.Replacement)) return false;
        }
        if (bundle.Keys.TryGetValue(Candidate, out var proposed) &&
            (intent == null || Parse<LibraryEffect>(proposed.Json) != intent.Effect)) return false;
        var history = EmptyHistory;
        foreach (var entry in receipts)
        {
            if (entry == null) return false;
            history = Extend(history, entry);
        }
        if (history != row.History) return false;
        string? previous = bundle.Keys.GetValueOrDefault(PreviousEffect)?.Json;
        if (row.Count == 0)
        {
            if (previous != null) return false;
        }
        else if (Decode(previous) is not { } old || old.Protocol != row.Protocol || old.Count != row.Count - 1 ||
            Hash(previous!) != receipts[^1].Before || Extend(old.History, receipts[^1]) != history) return false;

        var before = bundle.Keys.GetValueOrDefault(Prior)?.Json;
        var migration = bundle.Keys.GetValueOrDefault(Transition)?.Json;
        if (before == null && migration == null)
            return row.Count == 0 || BytesDigest(row.Data.Bytes) == receipts[^1].Replacement;
        if (Decode(before) is not { } prior || Parse<MigrationReceipt>(migration) is not { } change ||
            prior.Protocol != row.Protocol || prior.Schema != change.From || row.Schema != change.To ||
            change.From.Version >= change.To.Version ||
            change.Revision == 0 || change.Unix == 0 || change.Before != Hash(before!) || !Fingerprint(change.After) ||
            prior.Count > row.Count || !Preserved(prior.Data, row.Data)) return false;
        if (prior.Count == row.Count) return change.After == Hash(state);
        return (prior.Count + 1 < row.Count || change.After == Hash(previous!))
            && BytesDigest(row.Data.Bytes) == receipts[^1].Replacement;
    }

    private bool Proven(WorldStore.Bundle bundle, WorldStore.Header stamp, LibraryEffect[] expected)
    {
        if (_evidence is null) return expected.Length == 0;
        if (SavesRuntime.WorldFile is not { } file || expected.Any(x => x.Revision >= stamp.Revision)) return false;
        try
        {
            return _evidence.Matches(file, stamp, Scope, Array.AsReadOnly(expected))
                && Bundle == bundle && _store.ConfirmLibraryBundle(bundle) == stamp;
        }
        catch (Exception) { return false; }
    }
}
