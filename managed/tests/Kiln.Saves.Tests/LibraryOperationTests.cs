// SPDX-License-Identifier: MIT
using System.Text.Json;
using Xunit;
using static Kiln.InstanceHarness;
using E = Kiln.LibraryEffectStatus;
using S = Kiln.LibrarySaveStatus;

namespace Kiln;

public sealed partial class LibraryDomainTests
{
    // This is deliberately a fixture-only world format. Its evidence is on the fake
    // game side of the write boundary, outside the sidecar and its writer.
    private sealed class Grants : ILibraryEffectProof
    {
        public string Protocol => "market:grant-v1";
        internal readonly List<LibraryEffect> Applied = [];
        internal void Save(string file)
        {
            using var stream = new FileStream(file, FileMode.Append);
            JsonSerializer.Serialize(stream, Applied);
        }
        public bool Matches(string file, WorldStore.Header header, string scope, IReadOnlyList<LibraryEffect> expected)
        {
            if (scope != "library/market/wallet" || WorldStore.ReadHeader(file) != header) return false;
            var bytes = File.ReadAllBytes(file).AsSpan(0x24);
            return bytes.IsEmpty ? expected.Count == 0 : JsonSerializer.Deserialize<LibraryEffect[]>(bytes)!.SequenceEqual(expected);
        }
    }
    private readonly Grants _world = new();
    private void StartLedger()
    {
        Assert.Equal(S.Pending, WalletDomain.Initialize(V1, Wallet()));
        Confirm(40);
        Assert.Equal(S.Current, WalletDomain.Read(V1, out _));
    }
    private static readonly LibraryRequest Request = LibraryRequest.Bind("shop",
        Guid.Parse("173981a5-563b-48a7-9345-f57210674599"), "sale-42", "orchard:apple 10"u8);
    private LibrarySavedDomain WalletDomain => new(Store, "market", "wallet", _world);
    private void World(uint rev)
    {
        _h.WriteCurrentWorld(rev);
        _world.Save(_file);
    }
    private void Confirm(uint rev, bool shutdown = false)
    {
        World(rev);
        if (shutdown) _h.SaveFirstStagingOnly(rev, SaveReason.Shutdown);
        else _h.Save(rev);
    }
    private LibrarySavedDomain.Permit Prepare(LibrarySavedDomain wallet)
    {
        Assert.Equal(E.Pending, wallet.Reserve(V1, Request, [90], out var permit));
        Assert.NotNull(permit);
        Assert.Equal(E.Indeterminate, WalletDomain.Reserve(V1, Request, [90], out var duplicate));
        Assert.Null(duplicate);
        Assert.Equal(E.Pending, wallet.Apply(permit, _world.Applied.Add));
        Assert.Empty(_world.Applied);
        return permit;
    }
    private void AssertConflict()
    {
        foreach (var changed in new[]
        {
            Request with { Caller = "bazaar" }, Request with { Player = Guid.NewGuid() },
            LibraryRequest.Bind(Request.Caller, Request.Player, Request.Transaction, "orchard:apple 20"u8),
        })
        {
            Assert.Equal(E.Conflict, WalletDomain.Reserve(V1, changed, [80], out var permit));
            Assert.Null(permit);
            Assert.Equal(E.Conflict, WalletDomain.Status(changed, out var result));
            Assert.Null(result);
            Assert.Equal(E.Conflict, WalletDomain.Reconcile(changed));
        }
    }
    private void OneProvenGrant(LibrarySchema schema)
    {
        Assert.Equal(E.Confirmed, WalletDomain.Status(Request, out var receipt));
        Assert.Equal(Assert.Single(_world.Applied), receipt);
        Assert.Equal(E.Confirmed, WalletDomain.Reserve(schema, Request, [90], out var duplicate));
        Assert.Null(duplicate);
        Assert.Equal(E.Confirmed, WalletDomain.Reconcile(Request));
        Assert.Equal(S.Current, WalletDomain.Read(schema, out var value));
        Assert.Equal(90, value!.Bytes[0]);
        AssertConflict();
        Assert.Equal(S.Quarantined, Domain.Read(schema, out _)); // No world evidence reader.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGrantNeedsDurableIntentThenWorldEvidenceThenAConfirmedReceipt(bool shutdown)
    {
        StartLedger();
        var original = Raw();
        var wallet = WalletDomain;
        var permit = Prepare(wallet);
        AssertConflict();
        Assert.Equal(S.Pending, wallet.Read(V1, out _));
        Confirm(41, shutdown);
        Assert.Equal(E.Refused, WalletDomain.Apply(permit, _world.Applied.Add));
        Assert.Equal(E.Pending, wallet.Apply(permit, effect =>
        {
            _world.Applied.Add(effect);
            Assert.Equal(E.Refused, wallet.Apply(permit, _world.Applied.Add));
        }));
        Assert.Equal(E.Indeterminate, wallet.Reconcile(Request));
        Assert.Equal(E.Refused, wallet.Apply(permit, _world.Applied.Add));
        Assert.Equal(original, Raw());
        Confirm(42, shutdown);
        Assert.Equal(E.Indeterminate, wallet.Status(Request, out _));
        Assert.Equal(E.Pending, wallet.Reconcile(Request));
        Assert.Equal(original, Raw("effect-prior"));
        Assert.Equal(E.Indeterminate, wallet.Status(Request, out _));
        Assert.Equal(E.Indeterminate, wallet.Reconcile(Request));
        Confirm(43, shutdown);
        OneProvenGrant(V1);
        Restart(43);
        Assert.Equal(E.Refused, wallet.Status(Request, out _));
        OneProvenGrant(V1);
        int conversions = 0;
        var migrate = new LibraryMigration(V1, V2, x =>
        {
            conversions++;
            return x with { Bytes = [x.Bytes[0], 0] };
        });
        Assert.Equal(S.Pending, WalletDomain.Migrate(V2, migrate));
        Confirm(44);
        Restart(44);
        Assert.Equal(S.Current, WalletDomain.Migrate(V2, migrate));
        Assert.Equal(1, conversions);
        OneProvenGrant(V2);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AnUnconfirmedReceiptSurvivesAnotherSaveAndRestartWithoutAnotherGrant(bool staged, bool sameSession)
    {
        StartLedger();
        var wallet = WalletDomain;
        var original = Raw();
        var permit = Prepare(wallet);
        Confirm(41);
        Assert.Equal(E.Pending, wallet.Apply(permit, _world.Applied.Add));
        Assert.True(Bundle.Keys.ContainsKey("candidate"));
        World(42);
        if (staged) { _h.StageOnly(42); Written(); }
        else
        {
            WorldStore.IoHook = op => { if (op == "create") throw new IOException("fixture receipt writer"); };
            try { _h.Save(42); }
            finally { WorldStore.IoHook = _hook; }
            Assert.True(Store.Writer.WriteFailed(_h.Root, 42));
            Assert.Equal(DataMatch.Exact, Store.Match);
        }
        Assert.Equal(E.Indeterminate, wallet.Reconcile(Request));
        if (!sameSession) Restart(42, staged ? DataMatch.Staged : DataMatch.Older);
        Confirm(43);
        Restart(43);
        Assert.Equal(original, Raw());
        Assert.Equal(staged || sameSession, Bundle.Keys.ContainsKey("candidate"));
        Assert.Equal(!sameSession, Bundle.Keys.ContainsKey("quarantine"));
        Assert.Equal(E.Indeterminate, WalletDomain.Reserve(V1, Request, [90], out var again));
        Assert.Null(again);
        AssertConflict();
        Assert.NotEqual(S.Current, WalletDomain.Read(V1, out _));
        Assert.NotEqual(S.Current, WalletDomain.Migrate(V2, new LibraryMigration(V1, V2, x => x)));
        Assert.Equal(S.Refused, WalletDomain.Initialize(V1, Wallet()));
        // Identical header without the grant, and evidence for an unrelated grant.
        _h.WriteCurrentWorld(43);
        Assert.Equal(E.Indeterminate, WalletDomain.Reconcile(Request));
        var other = new Grants();
        other.Applied.Add(_world.Applied.Single() with { Request = Request with { Caller = "different" } });
        other.Save(_file);
        Assert.Equal(E.Indeterminate, WalletDomain.Reconcile(Request));
        World(43);
        Assert.Equal(E.Pending, WalletDomain.Reconcile(Request));
        Confirm(44, shutdown: true);
        Restart(44);
        OneProvenGrant(V1);
    }

    [Fact]
    public void ReserveIsNotExecutionAndAnInterruptedOrFailedReservationNeverConfersANewPermit()
    {
        StartLedger();
        var wallet = WalletDomain;
        var permit = Prepare(wallet);
        Restart(40);
        Assert.Equal(E.Refused, wallet.Apply(permit, _world.Applied.Add));
        wallet = WalletDomain;
        permit = Prepare(wallet);
        WorldStore.IoHook = op => { if (op == "create") throw new IOException("failed intent"); };
        try { Confirm(41); }
        finally { WorldStore.IoHook = _hook; }
        Assert.True(Store.Writer.WriteFailed(_h.Root, 41));
        Assert.Equal(E.Pending, wallet.Apply(permit, _world.Applied.Add));
        Confirm(42);
        Restart(42);
        Assert.Equal(E.Refused, wallet.Apply(permit, _world.Applied.Add));
        Assert.Equal(E.Indeterminate, WalletDomain.Reserve(V1, Request, [90], out var replay));
        Assert.Null(replay);
        Assert.Equal(E.Indeterminate, WalletDomain.Reconcile(Request));
        Assert.Empty(_world.Applied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnExceptionCannotAuthorizeAnotherAttemptWhetherOrNotTheEffectHappened(bool applied)
    {
        StartLedger();
        var wallet = WalletDomain;
        var permit = Prepare(wallet);
        Confirm(41);
        Assert.Equal(E.Indeterminate, wallet.Apply(permit, effect =>
        {
            if (applied) _world.Applied.Add(effect);
            throw new Exception("after entry");
        }));
        Assert.Equal(E.Refused, wallet.Apply(permit, _world.Applied.Add));
        Confirm(42);
        Restart(42);
        Assert.Equal(E.Indeterminate, WalletDomain.Reserve(V1, Request, [90], out _));
        Assert.Equal(applied ? E.Pending : E.Indeterminate, WalletDomain.Reconcile(Request));
        Confirm(43);
        Restart(43);
        if (applied) OneProvenGrant(V1);
        else
        {
            Assert.Empty(_world.Applied);
            Assert.Equal(E.Indeterminate, WalletDomain.Status(Request, out _));
            Assert.Equal(S.Pending, WalletDomain.Read(V1, out _));
        }
    }

    [Fact]
    public void ASecondGrantAfterMigrationCannotDisplaceTheFirstReceiptOrHideAGap()
    {
        StartLedger();
        var first = WalletDomain;
        var permit = Prepare(first);
        Confirm(41);
        Assert.Equal(E.Pending, first.Apply(permit, _world.Applied.Add));
        Confirm(42);
        Assert.Equal(E.Pending, first.Reconcile(Request));
        Confirm(43);
        Assert.Equal(S.Pending, first.Migrate(V2, new LibraryMigration(V1, V2, x => x)));
        Confirm(44);
        Restart(44);
        var second = WalletDomain;
        var next = LibraryRequest.Bind("shop", Request.Player, "sale-07", "orchard:apple 25"u8);
        Assert.Equal(E.Pending, second.Reserve(V2, next, [65], out var another));
        Confirm(45);
        Assert.Equal(E.Pending, second.Apply(another!, _world.Applied.Add));
        Confirm(46);
        Assert.Equal(E.Pending, second.Reconcile(next));
        Confirm(47);
        Restart(47);
        Assert.Equal(E.Confirmed, WalletDomain.Status(Request, out var old));
        Assert.Equal(E.Confirmed, WalletDomain.Status(next, out var last));
        Assert.Equal(_world.Applied[0], old);
        Assert.Equal(_world.Applied[1], last);
        Assert.Equal(S.Current, WalletDomain.Read(V2, out var wallet));
        Assert.Equal(65, wallet!.Bytes[0]);
        Bundle.Keys.Remove("receipt.sale-42");
        Confirm(48);
        Restart(48);
        Assert.Equal(E.Indeterminate, WalletDomain.Status(next, out _));
        Assert.Equal(E.Refused, WalletDomain.Reserve(V2, Request, [90], out _));
        Assert.Equal(S.Incompatible, WalletDomain.Read(V2, out _));
        Assert.Equal(2, _world.Applied.Count);
    }

    [Fact]
    public void RewritingAHeldIntentCannotClearAQuarantine()
    {
        StartLedger();
        var wallet = WalletDomain;
        var permit = Prepare(wallet);
        Confirm(41);
        Assert.Equal(E.Pending, wallet.Apply(permit, _world.Applied.Add));
        World(42);
        Restart(42, DataMatch.Older);
        // The decoded intent remains identical. The independently retained exact
        // source digest is the reason the edited record cannot be reconciled.
        Bundle.Keys["intent.sale-42"].Json = Raw("intent.sale-42").Replace("{", "{ ");
        Confirm(43);
        Restart(43);
        Assert.Equal(E.Indeterminate, WalletDomain.Reconcile(Request));
        Assert.Equal(S.Quarantined, WalletDomain.Read(V1, out _));
        Assert.Single(_world.Applied);
    }

    [Fact]
    public void AnEmptyHistoryCannotLoseItsProofRequirementWhenTheFirstReceiptIsMissing()
    {
        StartLedger();
        var wallet = WalletDomain;
        var permit = Prepare(wallet);
        Confirm(41);
        Assert.Equal(E.Pending, wallet.Apply(permit, _world.Applied.Add));
        Bundle.Keys.Remove("intent.sale-42");
        Bundle.Keys.Remove("candidate");
        Confirm(42);
        Restart(42);
        Assert.Equal(S.Quarantined, WalletDomain.Read(V1, out _));
        Assert.Equal(S.Quarantined, Domain.Read(V1, out _));
        Assert.Equal(S.Quarantined, Domain.Migrate(V2, new LibraryMigration(V1, V2, x => x)));
        Assert.Equal(E.Refused, WalletDomain.Reserve(V1, Request, [90], out _));
        Assert.Single(_world.Applied);
    }
}
