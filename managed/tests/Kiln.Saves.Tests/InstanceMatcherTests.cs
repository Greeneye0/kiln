// SPDX-License-Identifier: MIT
// The matcher's named cases (PLAN D6 rules 1 to 4, and the phase-2a conditions: a witness for every record, a settled
// witness and items as the loader made them for rule 1), on the pure function; and the load-order predicate.
using Xunit;

namespace Kiln;

public sealed class InstanceMatcherTests
{
    private static readonly InstanceFields Sword = Rec.Of(Rec.Sword, level: 5);
    private static readonly InstanceFields Sword7 = Rec.Of(Rec.Sword, level: 7);
    private static readonly InstanceFields Ring = Rec.Of(Rec.Ring, level: 2, perksAvailable: 2, perksUnlocked: 1);

    private static MatchRecord R(int slot, InstanceFields f, uint seen = 10, bool aside = false, bool onlyTrusted = false) => new(slot, f.Stable, seen, aside, onlyTrusted);

    private static MatchItem I(int slot, InstanceFields f, bool live = false) => new(slot, f, live);

    private static Witness Saw(bool settled, params (int slot, InstanceFields f)[] list) => new(list.Select(x => new WitnessEntry(x.slot, x.f)).ToList(), settled);

    /// <summary>The holder at the save of observation <paramref name="seen"/>, settled.</summary>
    private static Dictionary<uint, Witness> W(uint seen, params (int slot, InstanceFields f)[] list) => new() { [seen] = Saw(true, list) };

    /// <summary>A world holder unless <paramref name="world"/> is false (a player).</summary>
    private static MatchOutcome[] Run(MatchRecord[] records, MatchItem[] items, Dictionary<uint, Witness> witness, uint? trusted = null, bool asMade = true,
        bool world = true) =>
        InstanceMatcher.Match(records, witness, items, trusted, asMade, world);

    [Fact]
    public void ExactUnderTheWorldFilesOwnGenerationAttachesTwinsToTheirOwnSlots()
    {
        var o = Run([R(3, Sword), R(5, Sword)], [I(3, Sword), I(5, Sword), I(6, Ring)], W(10, (3, Sword), (5, Sword), (6, Ring)), trusted: 10);
        Assert.Equal((MatchKind.AttachExact, 0), (o[0].Kind, o[0].Item));
        Assert.Equal((MatchKind.AttachExact, 1), (o[1].Kind, o[1].Item));
    }

    [Fact]
    public void ExactWhenAPlayersInventoryEqualsItsWitnessAttachesTwinsToTheirOwnSlots()
    {
        var o = Run([R(3, Sword), R(5, Sword)], [I(3, Sword), I(5, Sword), I(6, Ring)], W(10, (3, Sword), (5, Sword), (6, Ring)), world: false);
        Assert.All(o, x => Assert.Equal(MatchKind.AttachExact, x.Kind));
        Assert.Equal([0, 1], o.Select(x => x.Item));
    }

    // ---- a player's record that waited through an earlier visit ----

    [Fact]
    public void ARecordThatWaitedThroughAVisitIsNotMatchedByItsSlotBesideALookAlike()
    {
        var gone = R(3, Sword, onlyTrusted: true) with { SatOut = true };
        var o = Run([gone, R(5, Sword) with { SatOut = true }], [I(3, Sword), I(5, Sword)], W(10, (3, Sword), (5, Sword)), world: false);
        Assert.Equal(MatchKind.Parked, o[0].Kind);           // of an item gone at the save: it keeps waiting
        Assert.Contains("waited through an earlier visit", o[0].Reason);
        Assert.Equal(MatchKind.SetAside, o[1].Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecordThatWaitedThroughAVisitComesBackWhereNoLookAlikeCanBeMeant(bool onlyTrusted)
    {
        var o = Run([R(3, Sword, onlyTrusted: onlyTrusted) with { SatOut = true }], [I(3, Sword), I(6, Ring)], W(10, (3, Sword), (6, Ring)), world: false);
        Assert.Equal((MatchKind.AttachExact, 0), (o[0].Kind, o[0].Item));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecordThatWaitedThroughAVisitDoesNotTakeTheOneLeftOfTwoSeenSince(bool onlyTrusted)
    {
        // the newest state (12, of the visit it waited through) had two swords; the one now may be the other one
        var states = W(10, (3, Sword));
        states[12] = Saw(true, (3, Sword), (5, Sword));
        var o = Run([R(3, Sword, onlyTrusted: onlyTrusted) with { SatOut = true }], [I(3, Sword)], states, world: false);
        Assert.Equal(onlyTrusted ? MatchKind.Parked : MatchKind.SetAside, o[0].Kind);
        Assert.Equal(-1, o[0].Item);
    }

    [Fact]
    public void ARecordThatWaitedThroughAVisitNeverCostsANewerOneItsItem()
    {
        var states = W(10, (3, Sword));
        states[12] = Saw(true, (3, Sword));
        var o = Run([R(3, Sword, onlyTrusted: true) with { SatOut = true }, R(3, Sword, seen: 12)], [I(3, Sword)], states, world: false);
        Assert.Equal(MatchKind.Parked, o[0].Kind);
        Assert.Equal((MatchKind.AttachExact, 0), (o[1].Kind, o[1].Item));
    }

    [Fact]
    public void AnOlderObservationIsNotTrustedByTheGeneration()
    {
        // generation 12 is the world file's own, but the records were observed at 10 (carried over unread): twins are not resolved
        var o = Run([R(3, Sword), R(5, Sword)], [I(3, Sword), I(5, Sword)], W(10, (3, Sword), (5, Sword), (7, Ring)), trusted: 12);
        Assert.All(o, x => Assert.Equal(MatchKind.SetAside, x.Kind));
    }

    [Fact]
    public void MovedWhenTheOneItemThatFitsIsInAnotherSlot()
    {
        var o = Run([R(3, Ring)], [I(7, Ring), I(3, Sword)], W(10, (3, Ring), (4, Sword)));
        Assert.Equal(MatchKind.AttachMoved, o[0].Kind);
        Assert.Equal(0, o[0].Item);
        Assert.Contains("moved from slot 3 to 7", o[0].Reason);
    }

    [Fact]
    public void UntrustedButStillInItsSlotIsExact()
    {
        var o = Run([R(3, Ring)], [I(3, Ring), I(4, Sword)], W(10, (3, Ring), (9, Sword)));
        Assert.Equal((MatchKind.AttachExact, 0), (o[0].Kind, o[0].Item));
    }

    [Fact]
    public void TwinsInAChangedHolderAreBothSetAside()
    {
        var o = Run([R(3, Sword), R(5, Sword)], [I(3, Sword), I(5, Sword), I(9, Ring)], W(10, (3, Sword), (5, Sword)));
        Assert.All(o, x => Assert.Equal(MatchKind.SetAside, x.Kind));
        Assert.All(o, x => Assert.Equal(-1, x.Item));
    }

    [Fact]
    public void OneRecordAndTwoCandidatesIsAmbiguous()
    {
        var o = Run([R(3, Sword)], [I(3, Sword), I(4, Sword)], W(10, (3, Sword)));
        Assert.Equal(MatchKind.SetAside, o[0].Kind);
        Assert.Contains("2 items and 1 record", o[0].Reason);
    }

    [Fact]
    public void TwoRecordsAndOneCandidateAreBothSetAside()
    {
        var o = Run([R(3, Sword), R(5, Sword)], [I(4, Sword)], W(10, (3, Sword), (5, Sword)));
        Assert.All(o, x => Assert.Equal(MatchKind.SetAside, x.Kind));
    }

    [Fact]
    public void NoCandidateIsParked()
    {
        var o = Run([R(3, Ring)], [I(3, Sword)], W(10, (3, Ring)));
        Assert.Equal(MatchKind.Parked, o[0].Kind);
    }

    [Fact]
    public void TheStableFingerprintMustAgree()
    {
        // same item id, other level: not the same item
        var o = Run([R(3, Sword)], [I(3, Sword7)], W(10, (3, Sword)), trusted: 10);
        Assert.Equal(MatchKind.Parked, o[0].Kind);
        var u = Run([R(3, Sword)], [I(3, Sword7)], W(10, (3, Sword)));
        Assert.Equal(MatchKind.Parked, u[0].Kind);
    }

    [Fact]
    public void ARecordSetAsideEarlierIsNeverAttached()
    {
        var o = Run([R(3, Ring, aside: true)], [I(3, Ring)], W(10, (3, Ring)), trusted: 10);
        Assert.Equal(MatchKind.AlreadyAside, o[0].Kind);
        Assert.False(o[0].Attached);
    }

    [Fact]
    public void ATrustedRecordWhoseOwnSlotIsEmptyWaitsInsteadOfMoving()
    {
        var o = Run([R(3, Ring)], [I(7, Ring)], W(10, (7, Ring)), trusted: 10);
        Assert.Equal(MatchKind.Parked, o[0].Kind);
    }

    [Fact]
    public void ARecordGoneAtTheSaveComesBackOnlyToAnUnchangedHolder()
    {
        var w = W(10, (3, Ring));
        var unchanged = Run([R(3, Ring, onlyTrusted: true)], [I(3, Ring)], w, world: false);
        Assert.Equal(MatchKind.AttachExact, unchanged[0].Kind);
        var changed = Run([R(3, Ring, onlyTrusted: true)], [I(4, Ring)], w, world: false);
        Assert.Equal(MatchKind.Parked, changed[0].Kind);
    }

    [Fact]
    public void AnItemThatAlreadyCarriesThisSessionsDataTakesNoRecord()
    {
        var o = Run([R(3, Ring)], [I(3, Ring, live: true)], W(10, (3, Ring)), trusted: 10);
        Assert.Equal(MatchKind.SetAside, o[0].Kind);
    }

    [Fact]
    public void AnOlderRecordWithTheFingerprintOfATrustedOneIsSetAside()
    {
        // seen 10 = trusted generation (twins in 3 and 5); a parked record from an earlier session has the same fingerprint
        var w = W(10, (3, Sword), (5, Sword));
        w[4] = Saw(true, (8, Sword));
        var o = Run([R(3, Sword, seen: 10), R(5, Sword, seen: 10), R(8, Sword, seen: 4)], [I(3, Sword), I(5, Sword)], w, trusted: 10);
        Assert.Equal(MatchKind.AttachExact, o[0].Kind);
        Assert.Equal(MatchKind.AttachExact, o[1].Kind);
        Assert.Equal(MatchKind.SetAside, o[2].Kind);
    }

    [Fact]
    public void TwoTrustedRecordsForOneSlotAreBothSetAside()
    {
        var w = W(4, (3, Sword));
        w[10] = Saw(true, (3, Sword));
        var o = Run([R(3, Sword, seen: 10), R(3, Sword, seen: 4)], [I(3, Sword)], w, world: false);
        Assert.All(o, x => Assert.Equal(MatchKind.SetAside, x.Kind));
    }

    [Fact]
    public void WitnessComparesDurabilityAndFuelAsRatios()
    {
        var a = Rec.Of(Rec.Can, fuel: 3200, fuelMax: 6400);
        var reloaded = Rec.Of(Rec.Can, fuel: 50, fuelMax: 100);  // the loader rebuilt max, same ratio
        var used = Rec.Of(Rec.Can, fuel: 3000, fuelMax: 6400);
        Assert.True(InstanceMatcher.SameAsWitness([new WitnessEntry(1, a)], [I(1, reloaded)]));
        Assert.False(InstanceMatcher.SameAsWitness([new WitnessEntry(1, a)], [I(1, used)]));
        Assert.False(InstanceMatcher.SameAsWitness([new WitnessEntry(1, a)], [I(2, a)]));
        Assert.False(InstanceMatcher.SameAsWitness([new WitnessEntry(1, a)], [I(1, a), I(2, Ring)]));
    }

    [Fact]
    public void TwinsWithDifferentWearSwappedUnseenAreNotTrusted()
    {
        // durability tells the twins apart in the witness, so a swap makes the holder untrusted, and the twins are set aside
        var worn = Rec.Of(Rec.Sword, durability: 50);
        var fresh = Rec.Of(Rec.Sword, durability: 90);
        var o = Run([R(3, worn, seen: 4), R(5, fresh, seen: 4)], [I(3, fresh), I(5, worn)], W(4, (3, worn), (5, fresh)));
        Assert.All(o, x => Assert.Equal(MatchKind.SetAside, x.Kind));
    }

    [Fact]
    public void ResultsAreIndexedByRecordAndEveryRecordGetsOne()
    {
        var recs = new[] { R(1, Ring), R(2, Sword), R(3, Sword), R(4, Sword7) };
        var o = Run(recs, [I(1, Ring), I(2, Sword), I(9, Sword7)], W(10, (1, Ring), (2, Sword), (3, Sword), (4, Sword7)));
        Assert.Equal(recs.Length, o.Length);
        Assert.Equal([0, 1, 2, 3], o.Select(x => x.Record));
        Assert.Equal(MatchKind.AttachExact, o[0].Kind);
        Assert.Equal(MatchKind.SetAside, o[1].Kind);   // two sword records, one sword
        Assert.Equal(MatchKind.SetAside, o[2].Kind);
        Assert.Equal(MatchKind.AttachMoved, o[3].Kind);
    }

    // ---- H3: no witness, no attachment ----

    [Fact]
    public void ARecordWithoutAWitnessIsSetAsideEvenWhenItIsTheOneFit()
    {
        var o = Run([R(3, Ring, seen: 10)], [I(7, Ring)], W(4, (3, Ring)));
        Assert.Equal(MatchKind.SetAside, o[0].Kind);
        Assert.Contains("without the holder's list", o[0].Reason);
        var never = Run([R(3, Ring, seen: 0)], [I(3, Ring)], new());
        Assert.Equal(MatchKind.SetAside, never[0].Kind);
    }

    [Fact]
    public void RuleOneThroughTheGenerationNeedsTheWitnessToo()
    {
        var o = Run([R(3, Sword), R(5, Sword)], [I(3, Sword), I(5, Sword)], new(), trusted: 10);
        Assert.All(o, x => Assert.Equal(MatchKind.SetAside, x.Kind));
    }

    // ---- H4: only a settled observation vouches for the holder ----

    [Fact]
    public void AnUnsettledWitnessDoesNotResolveTwinsButASingleFitStillAttaches()
    {
        var w = new Dictionary<uint, Witness> { [10] = Saw(false, (3, Sword), (5, Sword), (6, Ring)) };
        var o = Run([R(3, Sword), R(5, Sword), R(6, Ring)], [I(3, Sword), I(5, Sword), I(6, Ring)], w, trusted: 10);
        Assert.Equal(MatchKind.SetAside, o[0].Kind);
        Assert.Equal(MatchKind.SetAside, o[1].Kind);
        Assert.Equal(MatchKind.AttachExact, o[2].Kind);
        Assert.Contains("changed", o[2].Reason);   // decided by rule 2
    }

    [Fact]
    public void AnOlderPlayerStateWithALookAlikeTheInventoryIsNotNowRaisesNoDoubt()
    {
        // The second real rejoin: at save 43 the inventory had two equal swords (the record's at 26); the other one went
        // into a chest, the record's moved to 3 (saves 46, settled, and 47, the leave, read a step early). The inventory
        // now is save 46's and 47's: no file the client can have holds the second sword.
        var states = new Dictionary<uint, Witness>
        {
            [43] = Saw(true, (26, Sword), (27, Sword), (256, Ring)),
            [46] = Saw(true, (3, Sword), (256, Ring)),
            [47] = Saw(false, (3, Sword), (256, Ring)),
        };
        var rec = new MatchRecord(3, Sword.Stable, 47, Alt: [(43, 26), (46, 3)]);
        MatchItem[] now = [I(3, Sword), I(256, Ring)];
        var o = Run([rec], now, states, world: false);
        Assert.Equal(MatchKind.AttachExact, o[0].Kind);
        Assert.Contains("still in its slot 3", o[0].Reason);
        // not as the loader made it: the file may be save 43's with a sword taken out since the join, so the doubt stays
        Assert.Equal(MatchKind.SetAside, Run([rec], now, states, asMade: false, world: false)[0].Kind);
        // a world holder has one state, whatever it held
        Assert.Equal(MatchKind.SetAside, Run([new MatchRecord(3, Sword.Stable, 43)], [I(3, Sword)], states, trusted: null)[0].Kind);
        // an unsettled state with the look-alike may be a step away from the file: it still counts
        states[47] = Saw(false, (3, Sword), (4, Sword), (256, Ring));
        Assert.Equal(MatchKind.SetAside, Run([rec], now, states, world: false)[0].Kind);
        // the inventory equal to no state at all: the file is none Kiln knows, and every state counts again
        states[47] = Saw(false, (3, Sword), (256, Ring));
        Assert.Equal(MatchKind.SetAside, Run([rec], [I(3, Sword), I(256, Ring), I(9, Sword7)], new Dictionary<uint, Witness>
        {
            [43] = states[43], [46] = states[46], [47] = Saw(true, (3, Sword), (256, Ring)),
        }, world: false)[0].Kind);
    }

    [Fact]
    public void AStateWithTheItemAsAnotherKindBesideALookAlikeRaisesTheDoubt()
    {
        // At save 45 the item was Sword7 in slot 3 and a Sword stood in slot 6; then the look-alike left and the item became a
        // Sword. Back with the file of save 45, something moved before the match: the one Sword is the look-alike.
        var states = new Dictionary<uint, Witness> { [45] = Saw(true, (3, Sword7), (6, Sword)), [46] = Saw(true, (3, Sword)) };
        var rec = new MatchRecord(3, Sword.Stable, 46, Alt: [(45, 3)]);
        Assert.Equal(MatchKind.SetAside, Run([rec], [I(4, Sword7), I(6, Sword)], states, asMade: false, world: false)[0].Kind);
        // as made, the inventory shows it is that file, and the item is another kind in it: the value waits
        Assert.Equal(MatchKind.Parked, Run([rec], [I(3, Sword7), I(6, Sword)], states, world: false)[0].Kind);
        // without the look-alike there is nothing to doubt
        states[45] = Saw(true, (3, Sword7));
        Assert.Equal(MatchKind.AttachMoved, Run([rec], [I(5, Sword)], states, asMade: false, world: false)[0].Kind);
    }

    // ---- a player's state whose list a save could not read ----

    [Fact]
    public void AStateWhoseListWasNotReadButThatReadTheItemLetsRuleTwoAttachNeverRuleOne()
    {
        // Save 47 could not read the inventory's list but read the record's item in it, at slot 3: the file it sent holds it.
        var states = new Dictionary<uint, Witness> { [46] = Saw(true, (3, Sword), (6, Sword7)) };
        var rec = new MatchRecord(3, Sword.Stable, 46, Alt: [(47, 3)]);
        var o = Run([rec], [I(3, Sword), I(6, Sword7)], states, world: false);
        Assert.Equal(MatchKind.AttachExact, o[0].Kind);
        Assert.Contains("was not read", o[0].Reason);
        // twins: rule 1 would need every state's list, so they are not resolved
        var twins = new Dictionary<uint, Witness> { [46] = Saw(true, (3, Sword), (5, Sword)) };
        var o2 = Run([rec, new MatchRecord(5, Sword.Stable, 46, Alt: [(47, 5)])], [I(3, Sword), I(5, Sword)], twins, world: false);
        Assert.All(o2, x => Assert.Equal(MatchKind.SetAside, x.Kind));
        // the read states still raise the look-alike doubt
        var spare = new Dictionary<uint, Witness> { [46] = Saw(true, (3, Sword), (5, Sword)) };
        Assert.Equal(MatchKind.SetAside, Run([rec], [I(3, Sword)], spare, asMade: false, world: false)[0].Kind);
    }

    [Fact]
    public void AStateThatReadNeitherTheListNorTheItemSetsTheRecordAside()
    {
        // NotReadSlot: the file of save 47 may hold a look-alike where the item was
        var states = new Dictionary<uint, Witness> { [46] = Saw(true, (3, Sword)) };
        var o = Run([new MatchRecord(3, Sword.Stable, 46, Alt: [(47, InstanceMatcher.NotReadSlot)])], [I(3, Sword)], states, world: false);
        Assert.Equal(MatchKind.SetAside, o[0].Kind);
        Assert.Equal(InstanceMatcher.UnreadReason, o[0].Reason);
        Assert.NotEqual(InstanceMatcher.LegacyUnreadReason, o[0].Reason);   // never checked again as a pre-32.18 record
        // a record of an item gone at the save can only come back to an inventory shown unchanged: never with such a state
        var gone = Run([new MatchRecord(3, Sword.Stable, 46, OnlyTrusted: true, Alt: [(47, 3)])], [I(3, Sword)], states, world: false);
        Assert.Equal(MatchKind.SetAside, gone[0].Kind);
    }

    [Fact]
    public void AStateThatReadTheOwnInventoryWithNothingLikeTheItemInItLetsRuleTwoAttach()
    {
        // NothingLikeItSlot: save 45 came before the player's extra storage was restored and before they got the item
        var states = new Dictionary<uint, Witness> { [46] = Saw(true, (3, Sword)) };
        var rec = new MatchRecord(3, Sword.Stable, 46, Alt: [(45, InstanceMatcher.NothingLikeItSlot)]);
        Assert.Equal(MatchKind.AttachExact, Run([rec], [I(3, Sword)], states, world: false)[0].Kind);
        // back with the file of save 45: the item is not there, its value waits
        Assert.Equal(MatchKind.Parked, Run([rec], [I(6, Sword7)], states, world: false)[0].Kind);
        // what the extra storage held at save 45 is not known: never a value on, or past, a look-alike there
        Assert.Equal(MatchKind.SetAside, Run([rec], [I(1024, Sword)], states, world: false)[0].Kind);
        Assert.Equal(MatchKind.SetAside, Run([rec with { Slot = 1024 }], [I(3, Sword)], states, world: false)[0].Kind);
        // beside a state that read neither, or for an item gone at the save, it changes nothing
        Assert.Equal(MatchKind.SetAside, Run([rec with { Alt = [(45, InstanceMatcher.NothingLikeItSlot), (47, InstanceMatcher.NotReadSlot)] }],
            [I(3, Sword)], states, world: false)[0].Kind);
        Assert.Equal(MatchKind.SetAside, Run([rec with { OnlyTrusted = true }], [I(3, Sword)], states, world: false)[0].Kind);
    }

    [Fact]
    public void ARecordSavedBefore3218WithAStateNotReadGetsTheOneCheckAtItsFirstMatch()
    {
        // The last session before the update: 0.2.0-dev.32.17's shutdown save after a hosted quit wrote every record of the
        // character with the state nobody read as -2, and the record is matched for the first time now. Before this fix
        // (as in 32.17) it was set aside at once, so the last session's data never came back.
        var states = new Dictionary<uint, Witness>
        {
            [0x80000001] = Saw(true, (3, Sword), (256, Ring)),
            [46] = Saw(false, (3, Sword), (256, Ring)),
        };
        MatchRecord Saved(int slot, InstanceFields f, bool onlyTrusted = false) =>
            new(slot, f.Stable, 46, OnlyTrusted: onlyTrusted, Alt: [(0x80000001, slot), (47, InstanceMatcher.LegacyNotReadSlot)]);
        var o = Run([Saved(3, Sword), Saved(256, Ring)], [I(3, Sword), I(257, Ring)], states, world: false);
        Assert.Equal(MatchKind.AttachExact, o[0].Kind);
        Assert.Equal(MatchKind.AttachMoved, o[1].Kind);
        Assert.Contains("earlier Kiln", o[0].Reason);
        // not certain: set aside now (reported), with a reason that is never checked again
        var twins = Run([Saved(3, Sword), Saved(5, Sword)], [I(3, Sword), I(5, Sword)], states, world: false);
        Assert.All(twins, x => Assert.Equal(MatchKind.SetAside, x.Kind));
        Assert.All(twins, x => Assert.StartsWith(InstanceMatcher.LegacyCheckedPrefix, x.Reason));
        Assert.Equal(MatchKind.SetAside, Run([Saved(3, Sword)], [I(3, Sword), I(9, Sword)], states, world: false)[0].Kind);
        // a look-alike in any state Kiln read counts, also one the inventory now does not equal
        states[0x80000001] = Saw(true, (3, Sword), (4, Sword), (256, Ring));
        Assert.Equal(MatchKind.SetAside, Run([Saved(3, Sword)], [I(3, Sword), I(256, Ring)], states, world: false)[0].Kind);
        states[0x80000001] = Saw(true, (3, Sword), (256, Ring));
        // an item gone at the save, a state of 32.18 that read nothing, or data of this session on the item: set aside
        Assert.Equal(MatchKind.SetAside, Run([Saved(3, Sword, onlyTrusted: true)], [I(3, Sword)], states, world: false)[0].Kind);
        Assert.Equal(MatchKind.SetAside, Run([Saved(3, Sword) with { Alt = [(0x80000001, 3), (47, -2), (48, InstanceMatcher.NotReadSlot)] }],
            [I(3, Sword)], states, world: false)[0].Kind);
        Assert.Equal(MatchKind.SetAside, Run([Saved(3, Sword)], [I(3, Sword, live: true)], states, world: false)[0].Kind);
        // another record of its kind that is not set aside wants the item too; one set aside earlier does not take it from it
        var waiting = new MatchRecord(5, Sword.Stable, 46, Alt: [(0x80000001, -1)]);
        Assert.All(Run([Saved(3, Sword), waiting], [I(3, Sword)], states, asMade: false, world: false), x => Assert.Equal(MatchKind.SetAside, x.Kind));
        var asideBefore = new MatchRecord(5, Sword.Stable, 46, Aside: true, Alt: [(0x80000001, -1)]);
        var o2 = Run([Saved(3, Sword), asideBefore], [I(3, Sword)], states, world: false);
        Assert.Equal(MatchKind.AttachExact, o2[0].Kind);
        Assert.Equal(MatchKind.AlreadyAside, o2[1].Kind);
        // data put on the item again after an earlier quit set its first data aside: the last session's comes back, the
        // earlier one stays aside
        var o3 = Run([Saved(3, Sword) with { Aside = true, Retry = true }, Saved(3, Sword)], [I(3, Sword)], states, world: false);
        Assert.Equal(MatchKind.AlreadyAside, o3[0].Kind);
        Assert.Equal(MatchKind.AttachExact, o3[1].Kind);
    }

    [Fact]
    public void ARecordSetAsideBefore3218ForAStateNotReadIsCheckedOnceMoreByRuleTwo()
    {
        var states = new Dictionary<uint, Witness>
        {
            [0x80000001] = Saw(true, (3, Sword), (256, Ring)),
            [46] = Saw(false, (3, Sword), (256, Ring)),
        };
        MatchRecord Legacy(int slot, InstanceFields f, bool onlyTrusted = false) =>
            new(slot, f.Stable, 46, Aside: true, OnlyTrusted: onlyTrusted, Alt: [(0x80000001, slot), (47, -2)], Retry: true);
        var o = Run([Legacy(3, Sword), Legacy(256, Ring)], [I(3, Sword), I(257, Ring)], states, world: false);
        Assert.Equal(MatchKind.AttachExact, o[0].Kind);
        Assert.Equal(MatchKind.AttachMoved, o[1].Kind);
        Assert.Contains("set aside by an earlier Kiln", o[0].Reason);
        // not certain: it stays aside (AlreadyAside, nothing new to tell) with a reason that is not checked again
        var twoNow = Run([Legacy(3, Sword)], [I(3, Sword), I(9, Sword)], states, world: false);
        Assert.Equal(MatchKind.AlreadyAside, twoNow[0].Kind);
        Assert.StartsWith(InstanceMatcher.RetriedPrefix, twoNow[0].Reason);
        // a look-alike in any state Kiln read counts (no state is ruled out: the one not read may be the file)
        states[0x80000001] = Saw(true, (3, Sword), (4, Sword), (256, Ring));
        Assert.Equal(MatchKind.AlreadyAside, Run([Legacy(3, Sword)], [I(3, Sword), I(256, Ring)], states, world: false)[0].Kind);
        states[0x80000001] = Saw(true, (3, Sword), (256, Ring));
        // another record of its kind, set aside for any reason, wants the item too
        var other = new MatchRecord(5, Sword.Stable, 46, Aside: true, Alt: [(0x80000001, -1)]);
        Assert.Equal(MatchKind.AlreadyAside, Run([Legacy(3, Sword), other], [I(3, Sword)], states, world: false)[0].Kind);
        // an item gone at the save, or one with data of this session, stays aside
        Assert.Equal(MatchKind.AlreadyAside, Run([Legacy(3, Sword, onlyTrusted: true)], [I(3, Sword)], states, world: false)[0].Kind);
        Assert.Equal(MatchKind.AlreadyAside, Run([Legacy(3, Sword)], [I(3, Sword, live: true)], states, world: false)[0].Kind);
        // a waiting record of the same kind keeps the item: the old record set aside is not attached past it, and does not
        // cost it its item either (it is rule 2 as before the check existed)
        var waiting = Run([Legacy(3, Sword), new MatchRecord(3, Sword.Stable, 46, Alt: [(0x80000001, 3)])], [I(3, Sword)], states, asMade: false, world: false);
        Assert.Equal(MatchKind.AlreadyAside, waiting[0].Kind);
        Assert.Equal(MatchKind.AttachExact, waiting[1].Kind);
        // without the flag (another reason) a set-aside record is never looked at
        Assert.Equal(MatchKind.AlreadyAside, Run([Legacy(3, Sword) with { Retry = false }], [I(3, Sword)], states, world: false)[0].Kind);
    }

    // ---- H2: rule 1 needs the items as the loader made them ----

    [Fact]
    public void ItemsNotAsTheLoaderMadeThemTurnRuleOneOff()
    {
        var w = W(10, (3, Sword), (5, Sword), (6, Ring));
        var o = Run([R(3, Sword), R(5, Sword), R(6, Ring)], [I(3, Sword), I(5, Sword), I(6, Ring)], w, trusted: 10, asMade: false);
        Assert.Equal(MatchKind.SetAside, o[0].Kind);
        Assert.Equal(MatchKind.SetAside, o[1].Kind);
        Assert.Equal(MatchKind.AttachExact, o[2].Kind);
        var same = Run([R(3, Sword), R(5, Sword)], [I(3, Sword), I(5, Sword)], W(10, (3, Sword), (5, Sword)), asMade: false, world: false);
        Assert.All(same, x => Assert.Equal(MatchKind.SetAside, x.Kind));   // the witness alone does not do it either
    }

    // ---- phase 2b: a world holder needs the world file's own generation and an equal list ----

    [Fact]
    public void AWorldFileEditedWithItsHeaderKeptIsNotTrusted()
    {
        // generation 10 is the world file's own by its header, but the file was edited: the worn and the fresh sword swapped
        var worn = Rec.Of(Rec.Sword, durability: 50);
        var fresh = Rec.Of(Rec.Sword, durability: 90);
        var o = Run([R(3, worn), R(5, fresh)], [I(3, fresh), I(5, worn)], W(10, (3, worn), (5, fresh)), trusted: 10);
        Assert.All(o, x => Assert.Equal(MatchKind.SetAside, x.Kind));
    }

    [Fact]
    public void TheWitnessAloneVouchesForAPlayerNotForAWorldHolder()
    {
        var w = W(4, (3, Sword), (5, Sword));
        var chest = Run([R(3, Sword, seen: 4), R(5, Sword, seen: 4)], [I(3, Sword), I(5, Sword)], w, trusted: null);
        Assert.All(chest, x => Assert.Equal(MatchKind.SetAside, x.Kind));
        var player = Run([R(3, Sword, seen: 4), R(5, Sword, seen: 4)], [I(3, Sword), I(5, Sword)], w, world: false);
        Assert.All(player, x => Assert.Equal(MatchKind.AttachExact, x.Kind));
    }

    [Fact]
    public void LoadOrderAcceptsIdsAscendingInSlotOrderInOneRunAfterTheHolder()
    {
        var chest = new EntityId(1042);
        Assert.True(LoadOrder.AsMade(chest, true, [(3, 1043u), (8, 1044u)], 2, [3, 8], out _));   // the one lab data point
        Assert.True(LoadOrder.AsMade(chest, true, [], 0, [], out _));
        Assert.True(LoadOrder.AsMade(chest, true, [(3, 1043u)], 2, null, out _));            // without the loader's slots, one taken out
        Assert.True(LoadOrder.AsMade(chest, true, [(8, 1044u)], 2, null, out _));
        Assert.True(LoadOrder.AsMade(new EntityId(3), false, [(10, 5000u), (11, 5001u)], 2, null, out _));  // a player: no anchor
    }

    [Fact]
    public void LoadOrderRefusesASwapALaterItemAndItemsFromElsewhere()
    {
        var chest = new EntityId(1042);
        Assert.False(LoadOrder.AsMade(chest, true, [(3, 1044u), (8, 1043u)], 2, null, out var why));
        Assert.Contains("changed places", why);
        Assert.False(LoadOrder.AsMade(chest, true, [(3, 1043u), (8, 1045u)], 2, null, out why));     // made right after the load
        Assert.Contains("came in", why);
        Assert.False(LoadOrder.AsMade(chest, true, [(3, 1043u), (8, 1044u), (9, 1045u)], 2, null, out why));  // more than the loader made
        Assert.False(LoadOrder.AsMade(chest, true, [(3, 2001u), (8, 2002u)], 2, null, out why));     // a whole run made later
        Assert.Contains("not made with holder", why);
        Assert.False(LoadOrder.AsMade(chest, true, [(3, 1000u), (8, 1001u)], 2, null, out _));       // older than the holder
        Assert.False(LoadOrder.AsMade(new EntityId(3), false, [(10, 5000u), (11, 5002u)], 2, null, out _));
    }

    [Fact]
    public void WithTheLoadersSlotsKnownAMoveOrAShiftInOrderIsRefused()
    {
        var chest = new EntityId(1042);
        // made in 3 and 5; the one in 5 moved to 9: the order holds, the slot does not
        Assert.False(LoadOrder.AsMade(chest, true, [(3, 1043u), (9, 1044u)], 2, [3, 5], out var why));
        Assert.Contains("moved", why);
        // made in 3, 5, 8; the one in 5 taken out and the one in 3 shifted into 5: a twin would sit in the gone one's slot
        Assert.False(LoadOrder.AsMade(chest, true, [(5, 1043u), (8, 1045u)], 3, [3, 5, 8], out why));
        Assert.Contains("gone", why);
        Assert.True(LoadOrder.AsMade(chest, true, [(3, 1043u), (5, 1044u), (8, 1045u)], 3, [8, 3, 5], out _));
    }

    // ---- a player's join: the loader makes worn gear before the backpack ----

    private static readonly InstanceFields Helm = Rec.Of(Rec.Bow, level: 15, perksAvailable: 5, perksUnlocked: 5);

    /// <summary>A player's inventory as the real join of 2026-11-12 made it, as far as its log tells: the item in slot 256
    /// (entity 11643) first, the backpack's 20 items (slots 7 to 37) as one run ending at 11672 in slot 37.</summary>
    private static List<(int Slot, uint Id, StableFingerprint Stable)> RealJoin()
    {
        var list = new List<(int, uint, StableFingerprint)>();
        uint id = 11643;
        for (var s = 256; s <= 263; s++) list.Add((s, id++, Rec.Of(Rec.Ring, level: s).Stable));   // worn, link 0
        list.Add((266, id++, Rec.Of(Rec.Ring, level: 99).Stable));                                    // link 1
        list.Add((312, id++, Rec.Of(Rec.Can, level: 3).Stable));                                       // link 7
        int[] backpack = [7, 8, 10, 11, 12, 13, 14, 16, 17, 22, 24, 25, 26, 27, 28, 29, 31, 34, 35, 37];
        foreach (var s in backpack) list.Add((s, id++, (s is 26 or 27 ? Sword : Rec.Of(Rec.Sword, level: 100 + s)).Stable));
        list.Add((324, id++, Rec.Of(Rec.Can, level: 4).Stable));                                       // link 8
        list.Add((325, id++, Rec.Of(Rec.Can, level: 5).Stable));
        return list;
    }

    [Fact]
    public void APlayersJoinWithWornGearMadeBeforeTheBackpackIsAsMade()
    {
        var join = RealJoin();
        Assert.Equal(11672u, join.Single(i => i.Slot == 37).Id);
        // the check of world holders refuses it (the warning of the real join)
        Assert.False(LoadOrder.AsMade(new EntityId(1), false, join.Select(i => (i.Slot, i.Id)).ToList(), join.Count, null, out var flat));
        Assert.Contains("slot 256 (entity 11643) is older than the one in slot 37 (entity 11672)", flat);
        Assert.True(LoadOrder.AsMadeByLinks(join, out var why), why);
        Assert.Contains("link 0 (slots 256-263) 11643-11650 (8), link 1 (slots 264-271) 11651 (1), link 7 (slots 312-319) 11652 (1), " +
                        "the backpack 11653-11672 (20), link 8 (slots 320-327) 11673-11674 (2)", why);
        Assert.True(LoadOrder.AsMadeByLinks([], out _));
    }

    [Fact]
    public void APlayersJoinRefusesASwapInALinkABetweenLinksAndAnItemFromElsewhere()
    {
        List<(int Slot, uint Id, StableFingerprint Stable)> Swap(int a, int b) =>
            RealJoin().Select(i => i.Slot == a ? (b, i.Id, i.Stable) : i.Slot == b ? (a, i.Id, i.Stable) : i).ToList();
        // the twins in the backpack swapped (the fingerprints stay as they were, the ids do not)
        Assert.False(LoadOrder.AsMadeByLinks(Swap(26, 27), out var why));
        Assert.Contains("in the backpack the item in slot 27", why);
        // two worn items swapped within their link
        Assert.False(LoadOrder.AsMadeByLinks(Swap(256, 257), out why));
        Assert.Contains("in link 0", why);
        // a worn item and a backpack item trade places (links of several items): their ranges overlap
        Assert.False(LoadOrder.AsMadeByLinks(Swap(263, 7), out why));
        Assert.Contains("overlap", why);
        // an item from a chest (made long before the join) in place of the first backpack item: the ranges overlap
        var old = RealJoin().Select(i => i.Slot == 7 ? (7, 1043u, i.Stable) : i).ToList();
        Assert.False(LoadOrder.AsMadeByLinks(old, out why));
        Assert.Contains("overlap", why);
        // an item made since the join in place of the last one the loader made: outside the run
        var later = RealJoin().Select(i => i.Slot == 325 ? (325, 20000u, i.Stable) : i).ToList();
        Assert.False(LoadOrder.AsMadeByLinks(later, out why));
        Assert.Contains("came in", why);
    }

    [Fact]
    public void APlayersJoinWithLookAlikesInTwoLinksIsNotAsMade()
    {
        // A one-item link and a one-item backpack trading their items keeps every id check: only look-alikes make that
        // invisible, so look-alikes in two links turn the slot rule off (twins set aside, a unique item by rule 2).
        List<(int, uint, StableFingerprint)> worn = [(256, 500u, Helm.Stable), (10, 501u, Sword.Stable)];
        Assert.True(LoadOrder.AsMadeByLinks(worn, out _));
        List<(int, uint, StableFingerprint)> twins = [(256, 500u, Sword.Stable), (10, 501u, Sword.Stable)];
        Assert.False(LoadOrder.AsMadeByLinks(twins, out var why));
        Assert.Contains("look-alikes", why);
        Assert.Contains("slots 10, 256", why);
        // look-alikes inside one link are what the order check is for
        List<(int, uint, StableFingerprint)> backpack = [(256, 500u, Helm.Stable), (10, 501u, Sword.Stable), (11, 502u, Sword.Stable)];
        Assert.True(LoadOrder.AsMadeByLinks(backpack, out _));
    }

    // ---- Kiln player storage (0.2.0-dev.33.11) ----

    [Fact]
    public void APlayersJoinWithRestoredPlayerStoragePastSpanSlackIsStillAsMade()
    {
        // Reproduced Bug 1A geometry: 30 vanilla items (12555..12591, including twin rings in worn slots 257 & 258)
        // plus a Kiln player-storage item restored >350 entity ids later (holder 12960, item 12962 at flat slot 1024).
        var items = new List<(int Slot, uint Id, StableFingerprint Stable)>();
        uint id = 12555;
        items.Add((256, id++, Helm.Stable));
        items.Add((257, id++, Ring.Stable));                                           // twin ring #1 (link 0)
        items.Add((258, id++, Ring.Stable));                                           // twin ring #2 (link 0)
        for (var s = 259; s <= 263; s++) items.Add((s, id++, Rec.Of(Rec.Bow, level: s).Stable));
        for (var s = 0; s < 22; s++) items.Add((s, id++, Rec.Of(Rec.Sword, level: 20 + s).Stable));
        var lantern = Rec.Of(Rec.Can, level: 7).Stable;
        items.Add((1024, 12962u, lantern));                                            // lampenfach:fach (storage 0)
        var holders = new Dictionary<int, EntityId> { [LoadOrder.LinkGroup(1024)] = new(12960) };

        Assert.True(LoadOrder.AsMadeByLinks(items, out var why, holders), why);
        Assert.Contains("storage 0", why);
        Assert.True(LoadOrder.AsMadeByLinks(items, out why), why);

        // Multi-page storage (16+ slots in one storage holder): twins on different pages (1024 & 1032) stay in one group;
        // ascending ids pass and a swap across pages fails check 1.
        var multiPage = new List<(int Slot, uint Id, StableFingerprint Stable)>(items)
        {
            (1032, 12963u, lantern),
        };
        Assert.True(LoadOrder.AsMadeByLinks(multiPage, out why, holders), why);
        var swappedPages = multiPage.Select(i => i.Slot == 1024 ? (1032, i.Id, i.Stable) : i.Slot == 1032 ? (1024, i.Id, i.Stable) : i).ToList();
        Assert.False(LoadOrder.AsMadeByLinks(swappedPages, out why, holders));
        Assert.Contains("changed places", why);

        // A second storage holder (band 1, slots 1152..1215) restored later still passes.
        var twoHolders = new Dictionary<int, EntityId>(holders) { [LoadOrder.LinkGroup(1152)] = new(13400) };
        var twoStorages = new List<(int Slot, uint Id, StableFingerprint Stable)>(items)
        {
            (1152, 13402u, Rec.Of(Rec.Can, level: 8).Stable),
        };
        Assert.True(LoadOrder.AsMadeByLinks(twoStorages, out why, twoHolders), why);
    }

    [Fact]
    public void APlayersJoinWithLookAlikesAcrossVanillaAndPlayerStorageIsNotAsMade()
    {
        var items = new List<(int Slot, uint Id, StableFingerprint Stable)>
        {
            (257, 12555u, Ring.Stable),
            (10, 12556u, Sword.Stable),
            (1024, 12962u, Ring.Stable),                                               // look-alike of worn ring in storage 0
        };
        var holders = new Dictionary<int, EntityId> { [LoadOrder.LinkGroup(1024)] = new(12960) };
        Assert.False(LoadOrder.AsMadeByLinks(items, out var why, holders));
        Assert.Contains("look-alikes", why);
        Assert.Contains("slots 257, 1024", why);

        // Look-alikes across two distinct player-storage holders also trip check 4.
        var twoStorages = new List<(int Slot, uint Id, StableFingerprint Stable)>
        {
            (10, 12556u, Sword.Stable),
            (1024, 12962u, Ring.Stable),
            (1152, 13402u, Ring.Stable),
        };
        var twoHolders = new Dictionary<int, EntityId>
        {
            [LoadOrder.LinkGroup(1024)] = new(12960),
            [LoadOrder.LinkGroup(1152)] = new(13400),
        };
        Assert.False(LoadOrder.AsMadeByLinks(twoStorages, out why, twoHolders));
        Assert.Contains("look-alikes", why);
    }

    [Fact]
    public void APlayersJoinWithExternalItemsInVanillaOrStorageStillFailsLoadOrder()
    {
        var lantern = Rec.Of(Rec.Can, level: 7).Stable;
        var holders = new Dictionary<int, EntityId> { [LoadOrder.LinkGroup(1024)] = new(12960) };

        // Genuine external non-storage item with large entity id gap in vanilla still trips check 3a even with storage present.
        var externalVanilla = new List<(int Slot, uint Id, StableFingerprint Stable)>
        {
            (257, 12555u, Ring.Stable),
            (258, 12556u, Ring.Stable),
            (10, 12900u, Sword.Stable),                                                // >64 ids past 12556
            (1024, 12962u, lantern),
        };
        Assert.False(LoadOrder.AsMadeByLinks(externalVanilla, out var why, holders));
        Assert.Contains("came in", why);

        // Pre-existing chest item (older than vanilla and holder) placed into player storage trips check 3b.
        var chestInStorage = new List<(int Slot, uint Id, StableFingerprint Stable)>
        {
            (257, 12555u, Ring.Stable),
            (258, 12556u, Ring.Stable),
            (1024, 5000u, lantern),
        };
        Assert.False(LoadOrder.AsMadeByLinks(chestInStorage, out why, holders));
        Assert.Contains("came in", why);
        Assert.False(LoadOrder.AsMadeByLinks(chestInStorage, out why));                // even without holder map

        // Item crafted/spawned long after storage holder creation placed into storage trips anchor check.
        var lateInStorage = new List<(int Slot, uint Id, StableFingerprint Stable)>
        {
            (257, 12555u, Ring.Stable),
            (258, 12556u, Ring.Stable),
            (1024, 15000u, lantern),                                                   // far past holder 12960
        };
        Assert.False(LoadOrder.AsMadeByLinks(lateInStorage, out why, holders));
        Assert.Contains("were not made with storage holder", why);
    }

    [Fact]
    public void PlayerStorageNeverMasksSwappedVanillaTwinsInVouchedOrPossibleFiles()
    {
        var lantern = Rec.Of(Rec.Can, level: 7);
        var active = new HashSet<int> { LoadOrder.LinkGroup(1024) };
        var parked = new HashSet<int>();

        // Join0: Ring1@257, Ring2@258, storage empty. Save1: swapped (Ring1@258, Ring2@257), Lantern@1024 added.
        // Client brings Join0's vanilla file (same vanilla hash -> storage restores Save1's Lantern@1024) OR mod is disabled.
        var states = new Dictionary<uint, Witness>
        {
            [0x80000001] = Saw(true, (257, Ring), (258, Ring)),
            [1] = Saw(true, (257, Ring), (258, Ring), (1024, lantern)),
        };
        MatchRecord[] swapped =
        [
            new(258, Ring.Stable, 1, Alt: [(0x80000001, 257)]),
            new(257, Ring.Stable, 1, Alt: [(0x80000001, 258)]),
        ];
        // Both restored and disabled-storage views MUST treat swapped vanilla twins as ambiguous (never swap data).
        Assert.All(InstanceMatcher.Match(swapped, states, [I(257, Ring), I(258, Ring), I(1024, lantern)], null, true, false, active),
            x => Assert.Equal(MatchKind.SetAside, x.Kind));
        Assert.All(InstanceMatcher.Match(swapped, states, [I(257, Ring), I(258, Ring)], null, true, false, parked),
            x => Assert.Equal(MatchKind.SetAside, x.Kind));
        Assert.All(InstanceMatcher.Match(swapped, states, [I(257, Ring), I(258, Ring)], null, true, false, active),
            x => Assert.Equal(MatchKind.SetAside, x.Kind));

        // When the vanilla twins were NOT swapped (Ring1@257, Ring2@258 in both states), they attach cleanly whether
        // storage is restored, disabled/parked, or emptied elsewhere.
        MatchRecord[] unswapped =
        [
            new(257, Ring.Stable, 1, Alt: [(0x80000001, 257)]),
            new(258, Ring.Stable, 1, Alt: [(0x80000001, 258)]),
        ];
        Assert.All(InstanceMatcher.Match(unswapped, states, [I(257, Ring), I(258, Ring), I(1024, lantern)], null, true, false, active),
            x => Assert.Equal(MatchKind.AttachExact, x.Kind));
        Assert.All(InstanceMatcher.Match(unswapped, states, [I(257, Ring), I(258, Ring)], null, true, false, parked),
            x => Assert.Equal(MatchKind.AttachExact, x.Kind));
        Assert.All(InstanceMatcher.Match(unswapped, states, [I(257, Ring), I(258, Ring)], null, true, false, active),
            x => Assert.Equal(MatchKind.AttachExact, x.Kind));

        // PossibleFiles: Join0 had an untagged Sword@26 (record absent: -1); Save1 replaced it with tagged Sword@26 and
        // added Lantern@1024; Save2 unsettled. Rejoin with Join0's vanilla + Save1's Lantern must still doubt Join0!
        var doubtStates = new Dictionary<uint, Witness>
        {
            [0x80000001] = Saw(true, (26, Sword)),
            [1] = Saw(true, (26, Sword), (1024, lantern)),
            [2] = Saw(false, (26, Sword), (1024, lantern)),
        };
        var swordRec = new MatchRecord(26, Sword.Stable, 2, Alt: [(0x80000001, -1), (1, 26)]);
        var doubtOut = InstanceMatcher.Match([swordRec], doubtStates, [I(26, Sword), I(1024, lantern)], null, true, false, active);
        Assert.Equal(MatchKind.SetAside, doubtOut[0].Kind);
    }

    [Fact]
    public void PossibleFilesNeverDropsStorageTwinStateWhenStorageMatchesNoWitness()
    {
        var lantern = Rec.Of(Rec.Can, level: 7);
        var active = new HashSet<int> { LoadOrder.LinkGroup(1024) };

        // Save1: vanilla [10:Sword], storage [1024:LanternA].
        // Save2: vanilla [10:Sword, 11:Bow], storage [1024:LanternA, 1025:LanternB] (twins!).
        // Rejoin: vanilla [10:Sword] (matches Save1 vanilla), storage [1025:LanternB] (matches NO witness!).
        // Vanilla-only agreement with Save1 MUST NOT drop Save2's storage twin doubt.
        var states = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (11, Helm), (1024, lantern), (1025, lantern)),
        };
        var rec = new MatchRecord(1024, lantern.Stable, 2, Alt: [(1, 1024)]);
        var result = InstanceMatcher.Match([rec], states, [I(10, Sword), I(1025, lantern)], null, true, false, active);
        Assert.Equal(MatchKind.SetAside, result[0].Kind);

        // Even with an extra unsettled Save3 (whose storage does not match now), Save2 must still not be dropped.
        states[3] = Saw(false, (10, Sword), (11, Helm), (12, Ring), (1024, lantern));
        var rec3 = new MatchRecord(1024, lantern.Stable, 3, Alt: [(1, 1024), (2, 1024)]);
        var result3 = InstanceMatcher.Match([rec3], states, [I(10, Sword), I(1025, lantern)], null, true, false, active);
        Assert.Equal(MatchKind.SetAside, result3[0].Kind);
    }

    [Fact]
    public void InactiveStorageRecordNeverHijacksVanillaItemViaRuleTwo()
    {
        var lantern = Rec.Of(Rec.Can, level: 7);
        var parked = new HashSet<int>();                                                   // Band 0 (group 96) is disabled

        // Save1: vanilla [10:Sword], Band 0 [1024:LanternA].
        // Session2: Band 0 disabled, player looted an unrelated vanilla Lantern at slot 11.
        // Record for LanternA must stay Parked (waiting for Band 0), NEVER AttachMoved to vanilla slot 11!
        var states = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
        };
        var storedRec = new MatchRecord(1024, lantern.Stable, 1);
        var oneVanilla = InstanceMatcher.Match([storedRec], states, [I(10, Sword), I(11, lantern)], null, true, false, parked);
        Assert.Equal(MatchKind.Parked, oneVanilla[0].Kind);

        // Even with two vanilla lanterns while Band 0 is disabled, storedRec stays Parked (not prematurely SetAside).
        var twoVanilla = InstanceMatcher.Match([storedRec], states, [I(10, Sword), I(11, lantern), I(12, lantern)], null, true, false, parked);
        Assert.Equal(MatchKind.Parked, twoVanilla[0].Kind);

        // Mixed observations (vanilla at Join0, moved to Band 0 at Save1): when Band 0 is disabled and vanilla changed,
        // Rule 2 cannot know whether the item is still parked in Band 0 -> SetAside, never attach to vanilla slot 12.
        var mixedStates = new Dictionary<uint, Witness>
        {
            [0x80000001] = Saw(true, (10, Sword), (11, lantern)),
            [1] = Saw(true, (10, Sword), (1024, lantern)),
        };
        var mixedRec = new MatchRecord(1024, lantern.Stable, 1, Alt: [(0x80000001, 11)]);
        var mixedOut = InstanceMatcher.Match([mixedRec], mixedStates, [I(10, Sword), I(12, lantern), I(13, Helm)], null, true, false, parked);
        Assert.Equal(MatchKind.SetAside, mixedOut[0].Kind);
    }

    [Fact]
    public void VouchedRejectsVanillaTwinsWhenEarlierVanillaSameStateHadUnobservableStorageLookAlike()
    {
        var activeBand1Only = new HashSet<int> { LoadOrder.LinkGroup(1152) };              // Band 0 (1024) disabled, Band 1 (1152) active

        // Save1: vanilla [257:Ring1, 258:Ring2], Band 0 [1024:Ring3 (untagged)], Band 1 empty.
        // Save2: vanilla [257:Ring1, 258:Ring2], Band 0 empty, Band 1 [1152:Sword].
        // Rejoin with Band 0 disabled & Band 1 [1152:Sword]: client may have brought Save1's vanilla swapped with
        // Save1's Band 0 Ring3 elsewhere while server restored Save2's Band 1 -> Vouched must refuse, Rule 2 sets aside!
        var states = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (257, Ring), (258, Ring), (1024, Ring)),
            [2] = Saw(true, (257, Ring), (258, Ring), (1152, Sword)),
        };
        MatchRecord[] recs =
        [
            new(257, Ring.Stable, 2, Alt: [(1, 257)]),
            new(258, Ring.Stable, 2, Alt: [(1, 258)]),
        ];
        var result = InstanceMatcher.Match(recs, states, [I(257, Ring), I(258, Ring), I(1152, Sword)], null, true, false, activeBand1Only);
        Assert.All(result, x => Assert.Equal(MatchKind.SetAside, x.Kind));
    }

    [Fact]
    public void LoadOrderRejectsItemMovedFromNewerEmptiedStorageHolderAndHandlesTempHalfBandAndStorageOnly()
    {
        var lantern = Rec.Of(Rec.Can, level: 7).Stable;
        var sword = Rec.Of(Rec.Sword, level: 10).Stable;

        // Two storage holders created sequentially: H1=13000 (band 0), H2=13005 (band 1, now emptied).
        // Item 13007 was created with H2 (> 13005) and moved into H1 slot 1025: still within 2*2+64 of 13000,
        // so the newer-holder boundary check must catch it!
        var twoHolders = new Dictionary<int, EntityId>
        {
            [LoadOrder.LinkGroup(1024)] = new(13000),
            [LoadOrder.LinkGroup(1152)] = new(13005),
        };
        List<(int Slot, uint Id, StableFingerprint Stable)> movedFromH2 =
        [
            (257, 12555u, Ring.Stable),
            (1024, 13003u, lantern),
            (1025, 13007u, sword),
        ];
        Assert.False(LoadOrder.AsMadeByLinks(movedFromH2, out var why, twoHolders));
        Assert.Contains("were not made with storage holder", why);

        // Ordinary (1024..1087 -> group 96) and temp (1088..1151 -> group 97) half-bands are distinct link groups.
        Assert.NotEqual(LoadOrder.LinkGroup(1024), LoadOrder.LinkGroup(1088));
        var ordAndTempHolders = new Dictionary<int, EntityId>
        {
            [LoadOrder.LinkGroup(1024)] = new(13000),
            [LoadOrder.LinkGroup(1088)] = new(13100),
        };
        List<(int Slot, uint Id, StableFingerprint Stable)> storageOnly =
        [
            (1024, 13002u, lantern),
            (1088, 13102u, sword),
        ];
        Assert.True(LoadOrder.AsMadeByLinks(storageOnly, out why, ordAndTempHolders), why);
        Assert.Contains("storage 0 temp", why);

        // Empty live storage holder built after vanilla load still passes when > vanillaMax, and catches a vanilla item
        // created after that empty holder (within PlayerSpanSlack of vanillaLo).
        var emptyAfterVanilla = new Dictionary<int, EntityId> { [LoadOrder.LinkGroup(1024)] = new(12600) };
        List<(int Slot, uint Id, StableFingerprint Stable)> cleanVanilla =
        [
            (257, 12554u, Ring.Stable),
            (258, 12555u, Ring.Stable),
        ];
        Assert.True(LoadOrder.AsMadeByLinks(cleanVanilla, out why, emptyAfterVanilla), why);
        List<(int Slot, uint Id, StableFingerprint Stable)> craftedAfterEmptyHolder =
        [
            (257, 12554u, Ring.Stable),
            (258, 12605u, Ring.Stable),
        ];
        Assert.False(LoadOrder.AsMadeByLinks(craftedAfterEmptyHolder, out why, emptyAfterVanilla));
        Assert.Contains("not older than a live storage holder", why);
    }

    [Fact]
    public void VouchedAndPossibleFilesNeverAllowSwappedOrReplacedStorageItemsToReceiveWrongData()
    {
        var lantern = Rec.Of(Rec.Can, level: 7);
        var bow = Rec.Of(Rec.Bow, level: 8);
        var activeBand0 = new HashSet<int> { LoadOrder.LinkGroup(1024) };
        var activeBothBands = new HashSet<int> { LoadOrder.LinkGroup(1024), LoadOrder.LinkGroup(1152) };
        var parkedAll = new HashSet<int>();

        // 1. Swapped twins in Band 0 across saves with different vanilla: client brings Save1's vanilla while server
        // restores Save2's storage -> Vouched MUST return Ambiguous (SetAside), never swap data!
        var swappedStorageStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, Ring), (1025, Ring)),
            [2] = Saw(true, (10, Sword), (11, Helm), (1024, Ring), (1025, Ring)),
        };
        MatchRecord[] swappedStorageRecs =
        [
            new(1025, Ring.Stable, 2, Alt: [(1, 1024)]),
            new(1024, Ring.Stable, 2, Alt: [(1, 1025)]),
        ];
        var swappedOut = InstanceMatcher.Match(swappedStorageRecs, swappedStorageStates,
            [I(10, Sword), I(1024, Ring), I(1025, Ring)], null, true, false, activeBand0);
        Assert.All(swappedOut, x => Assert.Equal(MatchKind.SetAside, x.Kind));

        // Unswapped storage twins across saves with different vanilla still attach cleanly!
        MatchRecord[] unswappedStorageRecs =
        [
            new(1024, Ring.Stable, 2, Alt: [(1, 1024)]),
            new(1025, Ring.Stable, 2, Alt: [(1, 1025)]),
        ];
        var unswappedOut = InstanceMatcher.Match(unswappedStorageRecs, swappedStorageStates,
            [I(10, Sword), I(11, Helm), I(1024, Ring), I(1025, Ring)], null, true, false, activeBand0);
        Assert.All(unswappedOut, x => Assert.Equal(MatchKind.AttachExact, x.Kind));

        // 2. Storage item moved to vanilla and replaced by untagged look-alike in Band 0 (even if Band 1 toggled):
        // Save1: vanilla [10:Sword], Band 0 [1024:LanternA], Band 1 [1152:Bow].
        // Save2 (Band 1 off): vanilla [10:Sword, 11:LanternA], Band 0 [1024:LanternX].
        // Player banks LanternA offline, rejoins with Band 1 back on: [10:Sword, 1024:LanternX, 1152:Bow].
        // Both Vouched (all settled) and PossibleFiles (with an unsettled Join0) MUST SetAside, never attach to LanternX!
        var replacedStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern), (1152, bow)),
            [2] = Saw(true, (10, Sword), (11, lantern), (1024, lantern)),
        };
        var replacedRec = new MatchRecord(11, lantern.Stable, 2, Alt: [(1, 1024)]);
        var replacedOut = InstanceMatcher.Match([replacedRec], replacedStates,
            [I(10, Sword), I(1024, lantern), I(1152, bow)], null, true, false, activeBothBands);
        Assert.Equal(MatchKind.SetAside, replacedOut[0].Kind);

        replacedStates[0x80000001] = Saw(false, (10, Sword), (1024, lantern), (1152, bow));
        var replacedUnsettledRec = new MatchRecord(11, lantern.Stable, 2, Alt: [(0x80000001, 1024), (1, 1024)]);
        var replacedUnsettledOut = InstanceMatcher.Match([replacedUnsettledRec], replacedStates,
            [I(10, Sword), I(1024, lantern), I(1152, bow)], null, true, false, activeBothBands);
        Assert.Equal(MatchKind.SetAside, replacedUnsettledOut[0].Kind);

        // 3. Record whose latest saved slot is in disabled Band 0 (1024) must never vouch an older vanilla observation
        // matching an untagged look-alike (settled or unsettled), nor via an unlisted blind save in disabled Band 0.
        var inactiveLatestStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern)),
            [2] = Saw(true, (10, Sword), (11, lantern), (12, Helm), (1024, lantern)),
        };
        var inactiveLatestRec = new MatchRecord(1024, lantern.Stable, 2, Alt: [(1, 11)]);
        var inactiveLatestOut = InstanceMatcher.Match([inactiveLatestRec], inactiveLatestStates,
            [I(10, Sword), I(11, lantern)], null, true, false, parkedAll);
        Assert.Equal(MatchKind.SetAside, inactiveLatestOut[0].Kind);

        inactiveLatestStates[0x80000001] = Saw(false, (10, Sword), (11, lantern));
        var inactiveLatestUnsettled = new MatchRecord(1024, lantern.Stable, 2, Alt: [(0x80000001, 11), (1, 11)]);
        var inactiveLatestUnsettledOut = InstanceMatcher.Match([inactiveLatestUnsettled], inactiveLatestStates,
            [I(10, Sword), I(11, lantern)], null, true, false, parkedAll);
        Assert.Equal(MatchKind.SetAside, inactiveLatestUnsettledOut[0].Kind);

        // Blind save (unlisted witness 99) read the item in disabled Band 0 (1024): must SetAside, never attach to vanilla.
        var blindStates = new Dictionary<uint, Witness> { [1] = Saw(true, (10, Sword), (11, lantern)) };
        var blindRec = new MatchRecord(11, lantern.Stable, 1, Alt: [(99, 1024)]);
        var blindOut = InstanceMatcher.Match([blindRec], blindStates, [I(10, Sword), I(12, lantern)], null, true, false, parkedAll);
        Assert.Equal(MatchKind.SetAside, blindOut[0].Kind);

        // 4. Legitimate case: player had 2 lanterns in Band 0 at Save1, dropped one + looted Helm at Save2, unsettled
        // Save3 -> clean rejoin with Save2 still drops Save1's stale twin doubt and attaches!
        var clearedTwinsStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern), (1025, lantern)),
            [2] = Saw(true, (10, Sword), (11, Helm), (1024, lantern)),
            [3] = Saw(false, (10, Sword), (11, Helm), (1024, lantern)),
        };
        var clearedRec = new MatchRecord(1024, lantern.Stable, 3, Alt: [(1, 1024), (2, 1024)]);
        var clearedOut = InstanceMatcher.Match([clearedRec], clearedTwinsStates,
            [I(10, Sword), I(11, Helm), I(1024, lantern)], null, true, false, activeBand0);
        Assert.Equal(MatchKind.AttachExact, clearedOut[0].Kind);
    }

    [Fact]
    public void ParkedStorageTempReturnHalfBandReattachesOrdinaryHalfBandMetadata()
    {
        var lantern = Rec.Of(Rec.Can, level: 7);
        var tempBand0 = new HashSet<int> { LoadOrder.LinkGroup(1088) };                    // Band 0 temp return holder active (ordinary 96 off)
        var ordBand0 = new HashSet<int> { LoadOrder.LinkGroup(1024) };                     // Band 0 ordinary active (temp 97 off)

        var states = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
        };
        var storedRec = new MatchRecord(1024, lantern.Stable, 1);
        // When Band 0 returns via its temporary holder (1088), the record saved at ordinary 1024 attaches (AttachMoved)!
        var returned = InstanceMatcher.Match([storedRec], states, [I(10, Sword), I(1088, lantern)], null, true, false, tempBand0);
        Assert.Equal(MatchKind.AttachMoved, returned[0].Kind);
        Assert.Equal(1, returned[0].Item);

        // If an unrelated vanilla look-alike also exists alongside the returned item, never guess -> SetAside.
        var withVanillaTwin = InstanceMatcher.Match([storedRec], states, [I(10, Sword), I(11, lantern), I(1088, lantern)], null, true, false, tempBand0);
        Assert.Equal(MatchKind.SetAside, withVanillaTwin[0].Kind);

        // Reverse direction: a record re-parked from a temp return holder (1088, e.g. full backpack) recovers when ordinary
        // Band 0 (1024) is later re-enabled.
        var tempStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1088, lantern)),
        };
        var tempRec = new MatchRecord(1088, lantern.Stable, 1);
        var restored = InstanceMatcher.Match([tempRec], tempStates, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0);
        Assert.Equal(MatchKind.AttachMoved, restored[0].Kind);
        Assert.Equal(1, restored[0].Item);
    }

    [Fact]
    public void HalfBandPartnerNeverFalselySatisfiesObservabilityOrMasksSwappedStorageTwins()
    {
        var lantern = Rec.Of(Rec.Can, level: 7);
        var bow = Rec.Of(Rec.Bow, level: 8);
        var ordBand0 = new HashSet<int> { LoadOrder.LinkGroup(1024) };                     // ordinary 96 active, temp 97 inactive
        var tempBand0 = new HashSet<int> { LoadOrder.LinkGroup(1088) };                    // temp 97 active, ordinary 96 inactive
        var bothHalfBand0 = new HashSet<int> { LoadOrder.LinkGroup(1024), LoadOrder.LinkGroup(1088) };

        // 1. Ordinary 96 active, temp 97 inactive: record whose latest save was in temp 1088 (e.g. re-parked from failed
        // return) with an earlier vanilla 11 save MUST NOT vouch vanilla 11 or attach via Rule 2 to vanilla look-alike!
        var tempThenVanillaStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),
            [2] = Saw(true, (10, Sword), (1024, bow), (1088, lantern)),
        };
        var tempLatestRec = new MatchRecord(1088, lantern.Stable, 2, Alt: [(1, 11)]);
        var tempLatestOut = InstanceMatcher.Match([tempLatestRec], tempThenVanillaStates,
            [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0);
        Assert.Equal(MatchKind.SetAside, tempLatestOut[0].Kind);

        // 2. Ordinary 96 active, temp 97 inactive: record ONLY observed in temp 1088 stays Parked (never hijacks vanilla 11).
        var tempOnlyStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, bow), (1088, lantern)),
        };
        var tempOnlyRec = new MatchRecord(1088, lantern.Stable, 1);
        var tempOnlyOut = InstanceMatcher.Match([tempOnlyRec], tempOnlyStates,
            [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0);
        Assert.Equal(MatchKind.Parked, tempOnlyOut[0].Kind);

        // 3. Temp 97 active (returning a different item Bow in batch 1), ordinary 96 inactive: record saved in ordinary 1024
        // (still parked for batch 2) stays Parked and NEVER hijacks unrelated vanilla look-alike at slot 11!
        var batchStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern), (1025, bow)),
        };
        var batchRec = new MatchRecord(1024, lantern.Stable, 1);
        var batchOut = InstanceMatcher.Match([batchRec], batchStates,
            [I(10, Sword), I(11, lantern), I(1088, bow)], null, true, false, tempBand0);
        Assert.Equal(MatchKind.Parked, batchOut[0].Kind);

        // 4. Ordinary 96 active, temp 97 inactive: swapped twins in ordinary 96 where Save2 also had a transient temp-return
        // item at 1088 -> neither SameFiltered(..., Observable) nor storageSame may drop Save2! Both same-vanilla and
        // different-vanilla variants MUST SetAside, never swap the twin rings.
        var transientTempSameVanilla = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, Ring), (1025, Ring)),
            [2] = Saw(true, (10, Sword), (1024, Ring), (1025, Ring), (1088, bow)),
        };
        MatchRecord[] swappedOrdRecs =
        [
            new(1025, Ring.Stable, 2, Alt: [(1, 1024)]),
            new(1024, Ring.Stable, 2, Alt: [(1, 1025)]),
        ];
        Assert.All(InstanceMatcher.Match(swappedOrdRecs, transientTempSameVanilla,
            [I(10, Sword), I(1024, Ring), I(1025, Ring)], null, true, false, ordBand0),
            x => Assert.Equal(MatchKind.SetAside, x.Kind));

        var transientTempDiffVanilla = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, Ring), (1025, Ring)),
            [2] = Saw(true, (10, Sword), (11, Helm), (1024, Ring), (1025, Ring), (1088, bow)),
        };
        Assert.All(InstanceMatcher.Match(swappedOrdRecs, transientTempDiffVanilla,
            [I(10, Sword), I(1024, Ring), I(1025, Ring)], null, true, false, ordBand0),
            x => Assert.Equal(MatchKind.SetAside, x.Kind));

        // 5. PossibleFiles: unsettled join + Save1 matching now + Save2 where item was absent (-1) alongside a look-alike
        // at 1024 and a transient temp-return Bow at 1088 -> Save2 MUST stay in PossibleFiles (SetAside, never steal!).
        var transientPossibleStates = new Dictionary<uint, Witness>
        {
            [0x80000001] = Saw(false, (10, Sword), (1024, Ring)),
            [1] = Saw(true, (10, Sword), (1024, Ring)),
            [2] = Saw(true, (10, Sword), (11, Helm), (1024, Ring), (1088, bow)),
        };
        var transientPossibleRec = new MatchRecord(1024, Ring.Stable, 1, Alt: [(0x80000001, 1024), (2, -1)]);
        var transientPossibleOut = InstanceMatcher.Match([transientPossibleRec], transientPossibleStates,
            [I(10, Sword), I(1024, Ring)], null, true, false, ordBand0);
        Assert.Equal(MatchKind.SetAside, transientPossibleOut[0].Kind);

        // 6. Band 0 temp return (1088) must NOT satisfy an observation from a different inactive band (Band 1: 1152).
        var crossBandStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (1152, lantern)),
        };
        var crossBandRec = new MatchRecord(1152, lantern.Stable, 2, Alt: [(1, 1024)]);
        var crossBandOut = InstanceMatcher.Match([crossBandRec], crossBandStates,
            [I(10, Sword), I(1088, lantern)], null, true, false, tempBand0);
        Assert.Equal(MatchKind.SetAside, crossBandOut[0].Kind);

        // 7. When BOTH ordinary 96 and temp 97 exist simultaneously and match the witness, unswapped twins in 96 still attach.
        var bothLiveStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, Ring), (1025, Ring), (1088, bow)),
        };
        MatchRecord[] bothLiveRecs =
        [
            new(1024, Ring.Stable, 1),
            new(1025, Ring.Stable, 1),
        ];
        Assert.All(InstanceMatcher.Match(bothLiveRecs, bothLiveStates,
            [I(10, Sword), I(1024, Ring), I(1025, Ring), I(1088, bow)], null, true, false, bothHalfBand0),
            x => Assert.Equal(MatchKind.AttachExact, x.Kind));
    }

    [Fact]
    public void PartnerHalfBandRematerializationAndUnwitnessedStorageSlotNeverAttachToWrongItem()
    {
        var lantern = Rec.Of(Rec.Can, level: 7);
        var bow = Rec.Of(Rec.Bow, level: 8);
        var ordBand0 = new HashSet<int> { LoadOrder.LinkGroup(1024) };                     // ordinary 96 active, temp 97 inactive
        var tempBand0 = new HashSet<int> { LoadOrder.LinkGroup(1088) };                    // temp 97 active, ordinary 96 inactive
        var bothHalfBand0 = new HashSet<int> { LoadOrder.LinkGroup(1024), LoadOrder.LinkGroup(1088) };
        var parkedAll = new HashSet<int>();

        // 1. Temp 1088 slot reuse with ordinary 1024 look-alike:
        // Save1: temp 97 (1088: LanternA). Save2: vanilla (11: LanternA) + ordinary 96 (1024: untagged LanternB).
        // Later LanternA is removed offline and parked Band 0 releases LanternB into temp 97 slot 1088.
        // Both Vouched (settled) and PossibleFiles (with unsettled join), under {97} or {96, 97}, MUST SetAside!
        var tempReuseStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1088, lantern)),
            [2] = Saw(true, (10, Sword), (11, lantern), (1024, lantern)),
        };
        var tempReuseRec = new MatchRecord(11, lantern.Stable, 2, Alt: [(1, 1088)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([tempReuseRec], tempReuseStates, [I(10, Sword), I(1088, lantern)], null, true, false, tempBand0)[0].Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([tempReuseRec], tempReuseStates, [I(10, Sword), I(1088, lantern)], null, true, false, bothHalfBand0)[0].Kind);

        var tempReuseUnsettledStates = new Dictionary<uint, Witness>(tempReuseStates)
        {
            [0x80000001] = Saw(false, (10, Sword), (1088, lantern)),
        };
        var tempReuseUnsettledRec = new MatchRecord(11, lantern.Stable, 2, Alt: [(0x80000001, 1088), (1, 1088)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([tempReuseUnsettledRec], tempReuseUnsettledStates, [I(10, Sword), I(1088, lantern)], null, true, false, tempBand0)[0].Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([tempReuseUnsettledRec], tempReuseUnsettledStates, [I(10, Sword), I(1088, lantern)], null, true, false, bothHalfBand0)[0].Kind);

        // 2. Reverse direction: ordinary 1024 slot reuse with temp 1088 look-alike when record was absent (-1) at Save2.
        var ordReuseStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (11, Helm), (1088, lantern)),
        };
        var ordReuseRec = new MatchRecord(1024, lantern.Stable, 1, Alt: [(2, -1)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([ordReuseRec], ordReuseStates, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([ordReuseRec], ordReuseStates, [I(10, Sword), I(1024, lantern)], null, true, false, bothHalfBand0)[0].Kind);

        var ordReuseUnsettledStates = new Dictionary<uint, Witness>(ordReuseStates)
        {
            [0x80000001] = Saw(false, (10, Sword), (1024, lantern)),
        };
        var ordReuseUnsettledRec = new MatchRecord(1024, lantern.Stable, 1, Alt: [(0x80000001, 1024), (2, -1)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([ordReuseUnsettledRec], ordReuseUnsettledStates, [I(10, Sword), I(1024, lantern)], null, true, false, bothHalfBand0)[0].Kind);

        // 3. Swapped twin rings across half-bands: Save1 had temp 97 (1088: Ring2, 1089: Ring1), Save2 had ordinary 96
        // (1024: Ring1, 1025: Ring2). Live ordinary 96 (1024, 1025) could have re-materialized from Save1 -> SetAside!
        var crossHalfSwapStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1088, Ring), (1089, Ring)),
            [2] = Saw(true, (10, Sword), (1024, Ring), (1025, Ring)),
        };
        MatchRecord[] crossHalfSwapRecs =
        [
            new(1024, Ring.Stable, 2, Alt: [(1, 1089)]),
            new(1025, Ring.Stable, 2, Alt: [(1, 1088)]),
        ];
        Assert.All(InstanceMatcher.Match(crossHalfSwapRecs, crossHalfSwapStates,
            [I(10, Sword), I(1024, Ring), I(1025, Ring)], null, true, false, ordBand0),
            x => Assert.Equal(MatchKind.SetAside, x.Kind));

        // 4. Legitimate sole item moved across half-bands with no look-alikes still attaches cleanly in both directions.
        var soleHalfStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1088, lantern)),
            [2] = Saw(true, (10, Sword), (1024, lantern)),
        };
        var soleToOrd = new MatchRecord(1024, lantern.Stable, 2, Alt: [(1, 1088)]);
        Assert.Equal(MatchKind.AttachExact,
            InstanceMatcher.Match([soleToOrd], soleHalfStates, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);
        var soleToTemp = new MatchRecord(1088, lantern.Stable, 1, Alt: [(2, 1024)]);
        Assert.Equal(MatchKind.AttachExact,
            InstanceMatcher.Match([soleToTemp], soleHalfStates, [I(10, Sword), I(1088, lantern)], null, true, false, tempBand0)[0].Kind);

        // 5. Seen == 0 with r.Slot in storage (1024, e.g. ParkLeft after item returned from a world chest into Band 0)
        // and Alt holding an earlier vanilla observation (11):
        // (a) Band 0 disabled -> Rule 2 must SetAside, NEVER attach to an unrelated vanilla look-alike (slot 11 or 12)!
        // (b) Band 0 active & changed (empty instead of Bow) -> Vouched vanillaSame fallback must NOT vouch slot 11 when
        //     Save2 had an absent-record look-alike; PossibleFiles must keep Save2 (InvolvesStorage includes r.Slot)!
        // (c) Band 0 temp 97 active with sole returned item at 1088 -> legitimate partner return still attaches (AttachMoved)!
        var unseenStorageStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),
            [2] = Saw(true, (10, Sword), (1024, bow)),
        };
        var unseenStorageRec = new MatchRecord(1024, lantern.Stable, 0, Alt: [(1, 11), (2, -1)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([unseenStorageRec], unseenStorageStates, [I(10, Sword), I(12, lantern)], null, true, false, parkedAll)[0].Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([unseenStorageRec], unseenStorageStates, [I(10, Sword), I(11, lantern)], null, true, false, parkedAll)[0].Kind);

        var unseenLookAlikeStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),
            [2] = Saw(true, (10, Sword), (11, Helm), (12, lantern), (1024, bow)),
        };
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(unseenStorageRec, unseenStorageStates, [I(10, Sword), I(11, lantern)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([unseenStorageRec], unseenLookAlikeStates, [I(10, Sword), I(11, lantern)], null, true, false, ordBand0)[0].Kind);
        var unseenLookAlikeUnsettled = new Dictionary<uint, Witness>(unseenLookAlikeStates)
        {
            [0x80000001] = Saw(false, (10, Sword), (11, lantern), (1024, bow)),
        };
        var unseenLookAlikeUnsettledRec = new MatchRecord(1024, lantern.Stable, 0, Alt: [(0x80000001, 11), (1, 11), (2, -1)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([unseenLookAlikeUnsettledRec], unseenLookAlikeUnsettled, [I(10, Sword), I(11, lantern)], null, true, false, ordBand0)[0].Kind);

        var unseenPartnerReturn = InstanceMatcher.Match([unseenStorageRec], unseenStorageStates,
            [I(10, Sword), I(1088, lantern)], null, true, false, tempBand0);
        Assert.Equal(MatchKind.AttachMoved, unseenPartnerReturn[0].Kind);
        Assert.Equal(1, unseenPartnerReturn[0].Item);
    }

    [Fact]
    public void ActiveStorageUnwitnessedSlotCrossDomainAndBandShrinkNeverAttachToWrongItem()
    {
        var lantern = Rec.Of(Rec.Can, level: 7);
        var bow = Rec.Of(Rec.Bow, level: 8);
        var ordBand0 = new HashSet<int> { LoadOrder.LinkGroup(1024) };
        var bothBands = new HashSet<int> { LoadOrder.LinkGroup(1024), LoadOrder.LinkGroup(1152) };

        // 1. Seen == 0 with r.Slot (1025) in ACTIVE Band 0 while Band 0 still holds (1024, bow) matching Save1:
        //    Vouched (same.Count > 0) must return No, OnlyTrusted must Park (not attach to vanilla 11), and
        //    PossibleFiles must keep Save2's absent-record look-alike (12, lantern) -> SetAside!
        var unseenActiveStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),
            [2] = Saw(true, (10, Sword), (11, Helm), (12, lantern), (1024, bow)),
        };
        var unseenActiveRec = new MatchRecord(1025, lantern.Stable, 0, Alt: [(1, 11), (2, -1)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(unseenActiveRec, unseenActiveStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([unseenActiveRec], unseenActiveStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);
        var unseenOnlyTrusted = unseenActiveRec with { OnlyTrusted = true };
        Assert.Equal(MatchKind.Parked,
            InstanceMatcher.Match([unseenOnlyTrusted], unseenActiveStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);
        var unseenActiveUnsettled = new Dictionary<uint, Witness>(unseenActiveStates)
        {
            [0x80000001] = Saw(false, (10, Sword), (11, lantern), (1024, bow)),
        };
        var unseenActiveUnsettledRec = new MatchRecord(1025, lantern.Stable, 0, Alt: [(0x80000001, 11), (1, 11), (2, -1)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([unseenActiveUnsettledRec], unseenActiveUnsettled, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);
        // Storage-target variant (r.Slot in active Band 1 = 1152, older Alt in Band 0 = 1024): must also SetAside.
        var unseenCrossBandStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (1024, Helm), (1025, lantern)),
        };
        var unseenCrossBandRec = new MatchRecord(1152, lantern.Stable, 0, Alt: [(1, 1024), (2, -1)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(unseenCrossBandRec, unseenCrossBandStates, [I(10, Sword), I(1024, lantern)], null, false, bothBands).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([unseenCrossBandRec], unseenCrossBandStates, [I(10, Sword), I(1024, lantern)], null, true, false, bothBands)[0].Kind);
        // Legitimate sole Seen == 0 record returning to its own active storage slot 1025 (no look-alikes) attaches.
        var unseenSoleStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),
            [2] = Saw(true, (10, Sword), (1024, bow)),
        };
        Assert.Equal(MatchKind.AttachExact,
            InstanceMatcher.Match([unseenActiveRec], unseenSoleStates, [I(10, Sword), I(1024, bow), I(1025, lantern)], null, true, false, ordBand0)[0].Kind);

        // 2. Storage-latest (Seen != 0, r.Slot = 1025) must never vouch an older vanilla slot (11) or drop Save2 in
        //    PossibleFiles when Band 0 is active without 1025 (e.g. overflow-parked or vanilla-hash paired to Save1).
        var storageLatestStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),
            [2] = Saw(true, (10, Sword), (11, Helm), (12, lantern), (1024, bow), (1025, lantern)),
        };
        var storageLatestRec = new MatchRecord(1025, lantern.Stable, 2, Alt: [(1, 11)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(storageLatestRec, storageLatestStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([storageLatestRec], storageLatestStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);
        // Twin rings: Ring1 moved to storage 1025 at Save2 (StorageParked); player looted Ring3 at 257; Band 0 returns
        // without 1025 -> Ring1 must NOT vouch 257 (Ring3)!
        var movedRingStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (257, Ring), (258, Ring), (1024, bow)),
            [2] = Saw(true, (258, Ring), (1024, bow), (1025, Ring)),
        };
        var movedRingRec = new MatchRecord(1025, Ring.Stable, 2, Alt: [(1, 257)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([movedRingRec], movedRingStates, [I(257, Ring), I(258, Ring), I(1024, bow)], null, true, false, ordBand0)[0].Kind);
        // Legitimate sole item moved vanilla 11 -> storage 1025 then rolled back to Save1 (no look-alikes) attaches.
        var soleRollbackStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),
            [2] = Saw(true, (10, Sword), (1024, bow), (1025, lantern)),
        };
        var soleRollback = InstanceMatcher.Match([storageLatestRec], soleRollbackStates,
            [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0);
        Assert.Equal(MatchKind.AttachMoved, soleRollback[0].Kind);
        Assert.Equal(1, soleRollback[0].Item);

        // 3. Band 0 shrink/overflow (or rollback) where Save1 had (1024, LanternA) and Save2 had (1024, LanternB) +
        //    (1025, LanternA) or (1025, Bow) with record absent: neither same-vanilla nor different-vanilla may attach!
        var shrinkSameVanilla = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (1024, lantern), (1025, lantern)),
        };
        var shrinkRec = new MatchRecord(1025, lantern.Stable, 2, Alt: [(1, 1024)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(shrinkRec, shrinkSameVanilla, [I(10, Sword), I(1024, lantern)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([shrinkRec], shrinkSameVanilla, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);

        var shrinkAbsentSameVanilla = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (1024, lantern), (1025, bow)),
        };
        var shrinkAbsentRec = new MatchRecord(1024, lantern.Stable, 1, Alt: [(2, -1)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(shrinkAbsentRec, shrinkAbsentSameVanilla, [I(10, Sword), I(1024, lantern)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([shrinkAbsentRec], shrinkAbsentSameVanilla, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);

        var shrinkDiffVanilla = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (11, Helm), (1024, lantern), (1025, lantern)),
        };
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(shrinkRec, shrinkDiffVanilla, [I(10, Sword), I(1024, lantern)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([shrinkRec], shrinkDiffVanilla, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);

        var shrinkTwinsSameVanilla = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, Ring), (1025, Ring), (1026, Ring), (1027, Ring)),
            [2] = Saw(true, (10, Sword), (1024, Ring), (1025, Ring)),
        };
        MatchRecord[] shrinkTwinsRecs =
        [
            new(1024, Ring.Stable, 2, Alt: [(1, 1026)]),
            new(1025, Ring.Stable, 2, Alt: [(1, 1027)]),
        ];
        Assert.All(InstanceMatcher.Match(shrinkTwinsRecs, shrinkTwinsSameVanilla,
            [I(10, Sword), I(1024, Ring), I(1025, Ring)], null, true, false, ordBand0),
            x => Assert.Equal(MatchKind.SetAside, x.Kind));

        // Legitimate sole item moved 1024 -> 1025 within Band 0 while vanilla stayed unchanged still attaches!
        var soleStorageMoveStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (1025, lantern)),
        };
        var soleStorageMoveRec = new MatchRecord(1025, lantern.Stable, 2, Alt: [(1, 1024)]);
        Assert.Equal(MatchKind.AttachExact,
            InstanceMatcher.Match([soleStorageMoveRec], soleStorageMoveStates, [I(10, Sword), I(1025, lantern)], null, true, false, ordBand0)[0].Kind);
        Assert.Equal(MatchKind.AttachMoved,
            InstanceMatcher.Match([soleStorageMoveRec], soleStorageMoveStates, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);
    }

    [Fact]
    public void StorageShrinkRemapStaleSeenAndBlindSavesNeverAttachToWrongItem()
    {
        var lantern = Rec.Of(Rec.Can, level: 7);
        var bow = Rec.Of(Rec.Bow, level: 8);
        var ordBand0 = new HashSet<int> { LoadOrder.LinkGroup(1024) };
        var tempBand0 = new HashSet<int> { LoadOrder.LinkGroup(1088) };
        var parkedAll = new HashSet<int>();

        // 1. Band shrink / overflow with DIFFERENT vanilla when record was absent (-1) at Save2 (including OnlyTrusted
        //    and unsettled join), plus parked-entry slot remapping (Save2 had LanternB at 1025, remapped into 1024).
        var shrinkAbsentDiffVanilla = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (11, Helm), (1024, lantern), (1025, bow)),
        };
        var shrinkAbsentRec = new MatchRecord(1024, lantern.Stable, 1, Alt: [(2, -1)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(shrinkAbsentRec, shrinkAbsentDiffVanilla, [I(10, Sword), I(1024, lantern)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([shrinkAbsentRec], shrinkAbsentDiffVanilla, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);
        Assert.Equal(MatchKind.Parked,
            InstanceMatcher.Match([shrinkAbsentRec with { OnlyTrusted = true }], shrinkAbsentDiffVanilla, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);

        var shrinkAbsentUnsettled = new Dictionary<uint, Witness>(shrinkAbsentDiffVanilla)
        {
            [0x80000001] = Saw(false, (10, Sword), (1024, lantern)),
        };
        var shrinkAbsentUnsettledRec = new MatchRecord(1024, lantern.Stable, 1, Alt: [(0x80000001, 1024), (2, -1)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([shrinkAbsentUnsettledRec], shrinkAbsentUnsettled, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);

        var shrinkAbsentRemapped = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (11, Helm), (1025, lantern)),
        };
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(shrinkAbsentRec, shrinkAbsentRemapped, [I(10, Sword), I(1024, lantern)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([shrinkAbsentRec], shrinkAbsentRemapped, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);

        // 2. Three-save band shrink in PossibleFiles: Save1 (1024:A), Save2 (1024:B, 1025:A), Save3 (1025:A).
        //    Live (1024:B) after shrinking Save2 must keep Save2 in PossibleFiles -> SetAside!
        var threeSaveShrink = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (11, Helm), (1024, lantern), (1025, lantern)),
            [3] = Saw(true, (10, Sword), (12, bow), (1025, lantern)),
        };
        var threeSaveRec = new MatchRecord(1025, lantern.Stable, 3, Alt: [(1, 1024), (2, 1025)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([threeSaveRec], threeSaveShrink, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);

        // 3. Stale r.Seen in vanilla (11 or 257) while a strictly newer save in Alt moved the item into storage (1025):
        //    must neither vouch the older vanilla slot nor drop Save2 in PossibleFiles (active or inactive Band 0).
        var staleSeenStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),
            [2] = Saw(true, (10, Sword), (11, Helm), (12, lantern), (1024, bow), (1025, lantern)),
        };
        var staleSeenRec = new MatchRecord(11, lantern.Stable, 1, Alt: [(2, 1025)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(staleSeenRec, staleSeenStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleSeenRec], staleSeenStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleSeenRec], staleSeenStates, [I(10, Sword), I(11, lantern)], null, true, false, parkedAll)[0].Kind);

        var staleSeenUnsettled = new Dictionary<uint, Witness>(staleSeenStates)
        {
            [0x80000001] = Saw(false, (10, Sword), (11, lantern), (1024, bow)),
        };
        var staleSeenUnsettledRec = new MatchRecord(11, lantern.Stable, 1, Alt: [(0x80000001, 11), (2, 1025)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleSeenUnsettledRec], staleSeenUnsettled, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);

        var staleRingStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (257, Ring), (258, Ring), (1024, bow)),
            [2] = Saw(true, (258, Ring), (1024, bow), (1025, Ring)),
        };
        var staleRingRec = new MatchRecord(257, Ring.Stable, 1, Alt: [(2, 1025)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleRingRec], staleRingStates, [I(257, Ring), I(258, Ring), I(1024, bow)], null, true, false, ordBand0)[0].Kind);

        // 3b. Stale r.Seen from a join witness (JoinIdBase | 1) while a newer save (2 < JoinIdBase) moved the item
        //     into storage (1025): saves in a visit are strictly newer than the visit's join, so Vouched must defer
        //     and PossibleFiles must keep Save 2 (both active and inactive Band 0, and for twin rings).
        const uint join1 = InstanceMatcher.JoinIdBase | 1u;
        var staleJoinStates = new Dictionary<uint, Witness>
        {
            [join1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),
            [2] = Saw(true, (10, Sword), (11, Helm), (12, lantern), (1024, bow), (1025, lantern)),
        };
        var staleJoinRec = new MatchRecord(11, lantern.Stable, join1, Alt: [(2, 1025)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(staleJoinRec, staleJoinStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleJoinRec], staleJoinStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleJoinRec], staleJoinStates, [I(10, Sword), I(11, lantern)], null, true, false, parkedAll)[0].Kind);

        var staleJoinRingStates = new Dictionary<uint, Witness>
        {
            [join1] = Saw(true, (257, Ring), (258, Ring), (1024, bow)),
            [2] = Saw(true, (258, Ring), (1024, bow), (1025, Ring)),
        };
        var staleJoinRingRec = new MatchRecord(257, Ring.Stable, join1, Alt: [(2, 1025)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleJoinRingRec], staleJoinRingStates, [I(257, Ring), I(258, Ring), I(1024, bow)], null, true, false, ordBand0)[0].Kind);

        // 3c. Reverse cross-domain without explicit Witness.Order: stale r.Seen from Save 1 (< JoinIdBase) while a
        //     newer JoinIdBase | 2 witness (e.g. mid-visit StorageParked/StorageRestored) moved the item into storage
        //     (1025). Without Order, cross-domain ids cannot prove JoinIdBase | 2 is older, so Vouched must defer and
        //     PossibleFiles must keep JoinIdBase | 2 (never attach to a look-alike).
        const uint join2 = InstanceMatcher.JoinIdBase | 2u;
        var staleSaveVsJoin2States = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),
            [join2] = Saw(true, (10, Sword), (11, Helm), (12, lantern), (1024, bow), (1025, lantern)),
        };
        var staleSaveVsJoin2Rec = new MatchRecord(11, lantern.Stable, 1, Alt: [(join2, 1025)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(staleSaveVsJoin2Rec, staleSaveVsJoin2States, [I(10, Sword), I(11, lantern), I(1024, bow)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleSaveVsJoin2Rec], staleSaveVsJoin2States, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleSaveVsJoin2Rec], staleSaveVsJoin2States, [I(10, Sword), I(11, lantern)], null, true, false, parkedAll)[0].Kind);

        var staleSaveVsJoin2Rings = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (257, Ring), (258, Ring), (1024, bow)),
            [join2] = Saw(true, (258, Ring), (1024, bow), (1025, Ring)),
        };
        var staleSaveVsJoin2RingRec = new MatchRecord(257, Ring.Stable, 1, Alt: [(join2, 1025)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleSaveVsJoin2RingRec], staleSaveVsJoin2Rings, [I(257, Ring), I(258, Ring), I(1024, bow)], null, true, false, ordBand0)[0].Kind);

        // 3d. Exact chronological ordering with Witness.Order across interleaved saves (< JoinIdBase) and join/storage
        //     witnesses (>= JoinIdBase):
        //     - Save 1 (Order=1) -> mid-visit StorageParked JoinIdBase | 2 (Order=2): moving Ring1 from storage 1024 to
        //       backpack 11 (or storage 1024 -> 1025) before JoinIdBase | 2 must attach BOTH twin rings cleanly on
        //       exact rejoin (Save 1 is older, not newer!).
        var orderedMoveOutStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (12, Ring), (1024, Ring)) with { Order = 1 },
            [join2] = Saw(true, (10, Sword), (11, Ring), (12, Ring)) with { Order = 2 },
        };
        MatchRecord[] orderedMoveOutRecs =
        [
            new(11, Ring.Stable, join2, Alt: [(1, 1024)]),
            new(12, Ring.Stable, join2, Alt: [(1, 12)]),
        ];
        Assert.All(InstanceMatcher.Match(orderedMoveOutRecs, orderedMoveOutStates,
                [I(10, Sword), I(11, Ring), I(12, Ring)], null, true, false, ordBand0),
            x => Assert.Equal(MatchKind.AttachExact, x.Kind));

        var orderedMoveIntoStorageStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (257, Ring), (1025, Ring)) with { Order = 1 },
            [join2] = Saw(true, (10, Sword), (1024, Ring), (1025, Ring)) with { Order = 2 },
        };
        MatchRecord[] orderedMoveIntoStorageRecs =
        [
            new(1024, Ring.Stable, join2, Alt: [(1, 257)]),
            new(1025, Ring.Stable, join2, Alt: [(1, 1025)]),
        ];
        Assert.All(InstanceMatcher.Match(orderedMoveIntoStorageRecs, orderedMoveIntoStorageStates,
                [I(10, Sword), I(1024, Ring), I(1025, Ring)], null, true, false, ordBand0),
            x => Assert.Equal(MatchKind.AttachExact, x.Kind));

        //     - PossibleFiles with Witness.Order drops older Save 1 (Order=1, had twin) when newer JoinIdBase | 2
        //       (Order=2, twin & bow dropped) matches live items (otherwise R8's IsNewerObservation(1, join2)=true kept Save 1).
        var orderedDroppedTwinStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, Ring), (1024, bow), (1025, Ring)) with { Order = 1 },
            [join2] = Saw(true, (10, Helm), (1025, Ring)) with { Order = 2 },
        };
        var orderedDroppedTwinRec = new MatchRecord(1025, Ring.Stable, join2, Alt: [(1, 1025)]);
        Assert.Equal([join2],
            InstanceMatcher.PossibleFiles(orderedDroppedTwinRec, orderedDroppedTwinStates,
                [I(10, Helm), I(1025, Ring)], asMade: true, world: false, ordBand0).Select(o => o.Seen).ToArray());
        Assert.Equal(MatchKind.AttachExact,
            InstanceMatcher.Match([orderedDroppedTwinRec], orderedDroppedTwinStates,
                [I(10, Helm), I(1025, Ring)], null, true, false, ordBand0)[0].Kind);

        //     - Reverse with Witness.Order: stale Save 1 (Order=1) vs newer JoinIdBase | 2 (Order=2) still defers and
        //       sets aside; normal JoinIdBase | 1 (Order=1) -> Save 1 (Order=2) attaches both moved-out twins cleanly.
        var orderedStaleSaveStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)) with { Order = 1 },
            [join2] = Saw(true, (10, Sword), (11, Helm), (12, lantern), (1024, bow), (1025, lantern)) with { Order = 2 },
        };
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(staleSaveVsJoin2Rec, orderedStaleSaveStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleSaveVsJoin2Rec], orderedStaleSaveStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);

        var orderedJoinThenSaveStates = new Dictionary<uint, Witness>
        {
            [join1] = Saw(true, (10, Sword), (1024, Ring), (1026, Ring)) with { Order = 1 },
            [1] = Saw(true, (10, Sword), (11, Ring), (12, Ring)) with { Order = 2 },
        };
        MatchRecord[] orderedJoinThenSaveRecs =
        [
            new(11, Ring.Stable, 1, Alt: [(join1, 1024)]),
            new(12, Ring.Stable, 1, Alt: [(join1, 1026)]),
        ];
        Assert.All(InstanceMatcher.Match(orderedJoinThenSaveRecs, orderedJoinThenSaveStates,
                [I(10, Sword), I(11, Ring), I(12, Ring)], null, true, false, ordBand0),
            x => Assert.Equal(MatchKind.AttachExact, x.Kind));

        // 3e. Mixed legacy (Order=0) and ordered (Order>0) witnesses in one holder (both directions):
        //     - Ordered candidate (Order>0) vs legacy baseline (Order=0): always potentially newer (true),
        //       even in the same numeric domain with a smaller id, and cross-domain.
        //     - Legacy candidate (Order=0) vs ordered baseline (Order>0): cross-domain and same-domain larger id
        //       stay conservative (true), while same-domain smaller id (both order and id older) returns false.
        var mixedOrderedCandidateStates = new Dictionary<uint, Witness>
        {
            [5] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),                                           // legacy Order=0
            [2] = Saw(true, (10, Sword), (11, Helm), (12, lantern), (1024, bow), (1025, lantern)) with { Order = 1 },
        };
        var mixedOrderedCandidateRec = new MatchRecord(11, lantern.Stable, 5, Alt: [(2, 1025)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(mixedOrderedCandidateRec, mixedOrderedCandidateStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([mixedOrderedCandidateRec], mixedOrderedCandidateStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);

        var mixedOrderedCrossDomainStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)),                                           // legacy Order=0 (baseline)
            [join2] = Saw(true, (10, Sword), (11, Helm), (12, lantern), (1024, bow), (1025, lantern)) with { Order = 1 }, // ordered candidate
        };
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(staleSaveVsJoin2Rec, mixedOrderedCrossDomainStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([staleSaveVsJoin2Rec], mixedOrderedCrossDomainStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);

        // Reverse direction: legacy candidate (Order=0) vs ordered baseline (Order>0), cross-domain (true -> Vouch.No / SetAside)
        var mixedLegacyCandCrossStates = new Dictionary<uint, Witness>
        {
            [join2] = Saw(true, (10, Sword), (11, lantern), (1024, bow)) with { Order = 1 },                    // ordered baseline
            [1] = Saw(true, (10, Sword), (11, Helm), (12, lantern), (1024, bow), (1025, lantern)),              // legacy Order=0 candidate
        };
        var mixedLegacyCandCrossRec = new MatchRecord(11, lantern.Stable, join2, Alt: [(1, 1025)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(mixedLegacyCandCrossRec, mixedLegacyCandCrossStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([mixedLegacyCandCrossRec], mixedLegacyCandCrossStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);

        // Reverse direction: legacy candidate (Order=0) vs ordered baseline (Order>0), same-domain larger id (5 > 2 -> true -> Vouch.No / SetAside)
        var mixedLegacyCandLargerStates = new Dictionary<uint, Witness>
        {
            [2] = Saw(true, (10, Sword), (11, lantern), (1024, bow)) with { Order = 1 },                        // ordered baseline
            [5] = Saw(true, (10, Sword), (11, Helm), (12, lantern), (1024, bow), (1025, lantern)),              // legacy Order=0 candidate (5 > 2)
        };
        var mixedLegacyCandLargerRec = new MatchRecord(11, lantern.Stable, 2, Alt: [(5, 1025)]);
        Assert.Equal(Vouch.No,
            InstanceMatcher.Vouched(mixedLegacyCandLargerRec, mixedLegacyCandLargerStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, false, ordBand0).Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([mixedLegacyCandLargerRec], mixedLegacyCandLargerStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);

        // Reverse direction: legacy candidate (Order=0) vs ordered baseline (Order>0), same-domain smaller id (1 < 5 -> false -> attaches cleanly)
        var mixedLegacyCandOlderStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (12, Ring), (1024, Ring)),                                             // legacy Order=0 older save
            [5] = Saw(true, (10, Sword), (11, Ring), (12, Ring)) with { Order = 1 },                            // newer ordered save (baseline)
        };
        MatchRecord[] mixedLegacyCandOlderRecs =
        [
            new(11, Ring.Stable, 5, Alt: [(1, 1024)]),
            new(12, Ring.Stable, 5, Alt: [(1, 12)]),
        ];
        Assert.All(InstanceMatcher.Match(mixedLegacyCandOlderRecs, mixedLegacyCandOlderStates,
                [I(10, Sword), I(11, Ring), I(12, Ring)], null, true, false, ordBand0),
            x => Assert.Equal(MatchKind.AttachExact, x.Kind));

        // 4. Blind/unlisted save involving storage must never attach via Rule 2 (active band shrink, cross-domain
        //    vanilla look-alike, partner temp return, or vanilla blind save with storage look-alike).
        var blindStorageStates = new Dictionary<uint, Witness> { [1] = Saw(true, (10, Sword), (1024, lantern)) };
        var blindStorageRec = new MatchRecord(1024, lantern.Stable, 1, Alt: [(99, 1025)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([blindStorageRec], blindStorageStates, [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([blindStorageRec], blindStorageStates, [I(10, Sword), I(1088, lantern)], null, true, false, tempBand0)[0].Kind);

        var blindCrossStates = new Dictionary<uint, Witness> { [1] = Saw(true, (10, Sword), (11, lantern), (1024, bow)) };
        var blindCrossRec = new MatchRecord(11, lantern.Stable, 1, Alt: [(99, 1025)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([blindCrossRec], blindCrossStates, [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);
        var blindVanillaToStorageRec = new MatchRecord(11, lantern.Stable, 1, Alt: [(99, 11)]);
        Assert.Equal(MatchKind.SetAside,
            InstanceMatcher.Match([blindVanillaToStorageRec], blindCrossStates, [I(10, Sword), I(1024, bow), I(1025, lantern)], null, true, false, ordBand0)[0].Kind);

        // 5. Normal-flow non-regressions:
        //    (a) OnlyTrusted clean rollback to Save1 when Save2 had no look-alike in Band 0 still attaches.
        var cleanRollbackStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (1024, lantern)),
            [2] = Saw(true, (10, Sword), (11, Helm)),
        };
        Assert.Equal(MatchKind.AttachExact,
            InstanceMatcher.Match([shrinkAbsentRec with { OnlyTrusted = true }], cleanRollbackStates,
                [I(10, Sword), I(1024, lantern)], null, true, false, ordBand0)[0].Kind);

        //    (b) Twin ring legitimately moved from vanilla 257 into Band 0 slot 1024 alongside Ring2 at 1025 still attaches.
        var moveIntoStorageTwinStates = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (10, Sword), (257, Ring), (1025, Ring)),
            [2] = Saw(true, (10, Sword), (1024, Ring), (1025, Ring)),
        };
        MatchRecord[] movedIntoTwins =
        [
            new(1024, Ring.Stable, 2, Alt: [(1, 257)]),
            new(1025, Ring.Stable, 2, Alt: [(1, 1025)]),
        ];
        Assert.All(InstanceMatcher.Match(movedIntoTwins, moveIntoStorageTwinStates,
            [I(10, Sword), I(1024, Ring), I(1025, Ring)], null, true, false, ordBand0),
            x => Assert.Equal(MatchKind.AttachExact, x.Kind));

        //    (c) Pure vanilla blind save (unrelated Bow in storage) still attaches via Rule 2.
        Assert.Equal(MatchKind.AttachExact,
            InstanceMatcher.Match([blindVanillaToStorageRec], blindCrossStates,
                [I(10, Sword), I(11, lantern), I(1024, bow)], null, true, false, ordBand0)[0].Kind);
    }

    // ---- Per-fingerprint cross-link look-alike scoping (Task 1D, 0.2.0-dev.33.11) ----

    [Fact]
    public void CrossLinkIdenticalLookAlikesExcludeOnlyTheirOwnFingerprintNotUnrelatedTwins()
    {
        // RuinousRaccoon's exact geometry: twin rings in worn Link 1 (slots 266 & 267) plus two identical consumables/
        // full-durability items in two other link groups (backpack slot 10 + worn Link 0 slot 256).
        var consumable = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0);
        var fullSword = Rec.Of(Rec.Sword, level: 10, durability: 200, durabilityMax: 200);
        List<(int Slot, uint Id, InstanceFields Fields)> join =
        [
            (256, 12555u, consumable),          // link 0
            (257, 12556u, fullSword),           // link 0
            (266, 12557u, Ring),                // link 1 (twin ring #1)
            (267, 12558u, Ring),                // link 1 (twin ring #2)
            (10, 12553u, consumable),           // backpack (cross-link look-alike #1); made before the worn links here,
            (11, 12554u, fullSword),            // backpack (cross-link look-alike #2)  which is not the loader's order
        ];

        Assert.True(LoadOrder.AsMadeByLinks(join, out var why, out var cross), why);
        Assert.Contains("cross-link look-alikes excluded from slot match", why);
        Assert.Contains(consumable.Stable, cross);
        Assert.Contains(fullSword.Stable, cross);
        Assert.DoesNotContain(Ring.Stable, cross);

        // Matching with crossGroupLookAlikes: BOTH twin rings attach cleanly via Rule 1, while the cross-link swords
        // and consumables do NOT use Rule 1 and are set aside (zero wrong-item attachments).
        var live = join.Select(x => I(x.Slot, x.Fields)).ToArray();
        var states = W(1, join.Select(x => (x.Slot, x.Fields)).ToArray());
        MatchRecord[] recs =
        [
            R(266, Ring, seen: 1),
            R(267, Ring, seen: 1),
            R(257, fullSword, seen: 1),
            R(11, fullSword, seen: 1),
            R(256, consumable, seen: 1, onlyTrusted: true),
        ];

        var outcomes = InstanceMatcher.Match(recs, states, live, null, asMade: true, world: false, crossGroupLookAlikes: cross);
        Assert.Equal((MatchKind.AttachExact, 2), (outcomes[0].Kind, outcomes[0].Item));   // Ring@266
        Assert.Equal((MatchKind.AttachExact, 3), (outcomes[1].Kind, outcomes[1].Item));   // Ring@267
        Assert.Equal(MatchKind.SetAside, outcomes[2].Kind);                               // Sword@257 (cross-link!)
        Assert.Equal(MatchKind.SetAside, outcomes[3].Kind);                               // Sword@11 (cross-link!)
        Assert.Contains("across links", outcomes[2].Reason);
        Assert.Equal(MatchKind.Parked, outcomes[4].Kind);                                 // OnlyTrusted cross-link!
        Assert.Contains("another link", outcomes[4].Reason);
    }

    [Fact]
    public void CrossLinkLookAlikesWithDifferingDurabilityOrFuelFailWholeHolderAsMade()
    {
        // Witness-aliasing attack defense: Save 1 has (256: Sword 100, 10: Sword 50, 266: RingA, 267: RingB),
        // Save 2 swaps both (256: Sword 50, 10: Sword 100, 266: RingB, 267: RingA). Swapping the two Swords between
        // 1-item links passes Checks 1-3 and flips SameAsWitness from Save 1 to Save 2!
        var fullSword = Rec.Of(Rec.Sword, level: 10, durability: 100, durabilityMax: 100);
        var wornSword = Rec.Of(Rec.Sword, level: 10, durability: 50, durabilityMax: 100);
        var nearToleranceSword = Rec.Of(Rec.Sword, level: 10, durability: 999, durabilityMax: 1000);
        var fullThousandSword = Rec.Of(Rec.Sword, level: 10, durability: 1000, durabilityMax: 1000);
        var diffMaxSword = Rec.Of(Rec.Sword, level: 10, durability: 100, durabilityMax: 200);
        var fullLantern = Rec.Of(Rec.Can, level: 7, durability: 0, durabilityMax: 0, fuel: 100, fuelMax: 100);
        var halfLantern = Rec.Of(Rec.Can, level: 7, durability: 0, durabilityMax: 0, fuel: 50, fuelMax: 100);
        var diffFuelMax = Rec.Of(Rec.Can, level: 7, durability: 0, durabilityMax: 0, fuel: 100, fuelMax: 200);

        // In every list here the backpack was made before the worn links, which is not the loader's order: the ids cannot
        // rule out that whole links traded places (InstanceTwinRelogTests and ...InTheLoadersLinkOrder... cover that order).

        // 1. Differing durability across links fails whole holder.
        List<(int Slot, uint Id, InstanceFields Fields)> diffDur =
        [
            (256, 500u, fullSword),
            (266, 501u, Ring),
            (267, 502u, Ring),
            (10, 499u, wornSword),
        ];
        Assert.False(LoadOrder.AsMadeByLinks(diffDur, out var why, out var cross));
        Assert.Contains("differing durability/fuel", why);
        Assert.Empty(cross);

        // 2. Even within RatioTolerance (999/1000 vs 1000/1000 -> diff 0.001 <= 0.002), exact equality rejects it!
        List<(int Slot, uint Id, InstanceFields Fields)> nearTol =
        [
            (256, 500u, fullThousandSword),
            (266, 501u, Ring),
            (267, 502u, Ring),
            (10, 499u, nearToleranceSword),
        ];
        Assert.False(LoadOrder.AsMadeByLinks(nearTol, out why, out cross));
        Assert.Contains("differing durability/fuel", why);
        Assert.Empty(cross);

        // 3. Differing DurabilityMax fails whole holder.
        List<(int Slot, uint Id, InstanceFields Fields)> diffMax =
        [
            (256, 500u, fullSword),
            (10, 499u, diffMaxSword),
        ];
        Assert.False(LoadOrder.AsMadeByLinks(diffMax, out _, out cross));
        Assert.Empty(cross);

        // 4. Differing Fuel and FuelMax fail whole holder.
        Assert.False(LoadOrder.AsMadeByLinks([(256, 500u, fullLantern), (10, 499u, halfLantern)], out _, out _));
        Assert.False(LoadOrder.AsMadeByLinks([(256, 500u, fullLantern), (10, 499u, diffFuelMax)], out _, out _));

        // 5. Third item in the same group with differing durability also fails whole holder (prevents 3-item rotation).
        List<(int Slot, uint Id, InstanceFields Fields)> thirdDiff =
        [
            (256, 500u, fullSword),
            (10, 498u, fullSword),
            (11, 499u, wornSword),
            (266, 503u, Ring),
            (267, 504u, Ring),
        ];
        Assert.False(LoadOrder.AsMadeByLinks(thirdDiff, out _, out cross));
        Assert.Empty(cross);
    }

    [Fact]
    public void LookAlikesWithDifferingFuelInTheBackpackAndPlayerStorageKeepTheHolderAsMade()
    {
        // RuinousRaccoon's 33.15 log (0.2.0-dev.33.16): "look-alikes 0x9f5a3ad0 level 1 with differing durability/fuel in the
        // backpack and storage 0 (slots 2, 1024)" turned rule 1 off for the whole character, twin rings with it. No
        // reordering that passes checks 1-3 moves an item between the character's links and player storage: every storage
        // id is above every character id, and each part's slots are fixed.
        var lowLamp = Rec.Of(Rec.Can, level: 1, fuel: 20, fuelMax: 100);
        var highLamp = Rec.Of(Rec.Can, level: 1, fuel: 80, fuelMax: 100);
        List<(int Slot, uint Id, InstanceFields Fields)> items =
        [
            (266, 12555u, Ring),
            (267, 12556u, Ring),
            (2, 12557u, lowLamp),
            (1024, 12962u, highLamp),
        ];
        var holders = new Dictionary<int, EntityId> { [LoadOrder.LinkGroup(1024)] = new(12960) };
        Assert.True(LoadOrder.AsMadeByLinks(items, out var why, out var cross, holders), why);
        Assert.Contains(lowLamp.Stable, cross);                                           // rule 1 stays off for the lamps only
        Assert.DoesNotContain(Ring.Stable, cross);
        Assert.Contains("durability/fuel differ only where the ids rule out a swap", why);
        Assert.True(LoadOrder.AsMadeByLinks(items, out why, out cross), why);             // the holder map unknown: same zones
        Assert.Contains(lowLamp.Stable, cross);

        // A third lamp in a worn link made after the backpack (not the loader's order): two links of the character's own
        // zone with differing fuel still fail the holder.
        List<(int Slot, uint Id, InstanceFields Fields)> inTwoCharacterLinks = [.. items, (257, 12558u, highLamp)];
        Assert.False(LoadOrder.AsMadeByLinks(inTwoCharacterLinks, out why, out cross, holders));
        Assert.Contains("differing durability/fuel", why);
        Assert.Empty(cross);

        // Two player-storage holders: each holder's ids lie between it and the next one, so their links are zones of their
        // own; with the holders unknown both are one storage zone, and differing fuel fails the holder.
        List<(int Slot, uint Id, InstanceFields Fields)> twoStorages =
        [
            (266, 12555u, Ring),
            (267, 12556u, Ring),
            (1024, 12962u, lowLamp),
            (1152, 13402u, highLamp),
        ];
        var twoHolders = new Dictionary<int, EntityId>
        {
            [LoadOrder.LinkGroup(1024)] = new(12960),
            [LoadOrder.LinkGroup(1152)] = new(13400),
        };
        Assert.True(LoadOrder.AsMadeByLinks(twoStorages, out why, out cross, twoHolders), why);
        Assert.Contains(lowLamp.Stable, cross);
        Assert.False(LoadOrder.AsMadeByLinks(twoStorages, out why, out _));
        Assert.Contains("differing durability/fuel", why);

        Assert.Equal(-2, LoadOrder.LinkZone(LoadOrder.LinkGroup(2), twoHolders));
        Assert.Equal(LoadOrder.LinkZone(LoadOrder.LinkGroup(256), null), LoadOrder.LinkZone(LoadOrder.LinkGroup(2), null));
        Assert.Equal(12960, LoadOrder.LinkZone(LoadOrder.LinkGroup(1024), twoHolders));
        Assert.Equal(13400, LoadOrder.LinkZone(LoadOrder.LinkGroup(1152), twoHolders));
        Assert.Equal(-1, LoadOrder.LinkZone(LoadOrder.LinkGroup(1152), null));
    }

    private static WitnessEntry[] Entries(params (int Slot, InstanceFields Fields)[] list) =>
        list.Select(x => new WitnessEntry(x.Slot, x.Fields)).ToArray();

    [Fact]
    public void TorchesWithDifferentFuelInTwoCharacterLinksFailTheHolderOnlyWhenASavedStateHasThemInAnotherArrangement()
    {
        // 0.2.0-dev.33.16 review: a lit torch in a worn link and a spare in the backpack, no data on either, turned rule 1
        // off for the whole character, twin rings included. Their fuel decides which saved state the inventory looks like,
        // so the look-alikes' own lack of records does not make them harmless; but an unseen swap of them can only make the
        // inventory look like a state that holds them in another arrangement of the fuel they have now.
        var lit = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0, fuel: 60, fuelMax: 100);
        var spare = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0, fuel: 100, fuelMax: 100);
        var nearlyLit = lit with { Fuel = 600, FuelMax = 1000 + 1 };                 // within RatioTolerance of lit
        List<(int Slot, uint Id, InstanceFields Fields)> join =
        [
            (256, 500u, lit),       // worn link 0
            (266, 501u, Ring),      // worn link 1 (twin ring #1)
            (267, 502u, Ring),      // worn link 1 (twin ring #2)
            (10, 499u, spare),      // the backpack, made before the worn links (not the loader's order)
        ];
        var fullBoth = Entries((256, spare), (266, Ring), (267, Ring), (10, spare)); // both full: before the torch was lit
        var asNow = Entries((256, lit), (266, Ring), (267, Ring), (10, spare));
        var swapped = Entries((256, spare), (266, Ring), (267, Ring), (10, lit));
        var nearlySwapped = Entries((256, spare), (266, Ring), (267, Ring), (10, nearlyLit));
        var moved = Entries((256, lit), (266, Ring), (267, Ring), (11, spare));    // a look-alike's slot differs

        Assert.False(LoadOrder.AsMadeByLinks(join, out var why, out var cross));      // no states given: the old rule
        Assert.Contains("differing durability/fuel", why);

        Assert.True(LoadOrder.AsMadeByLinks(join, out why, out cross, null, [fullBoth, asNow, moved]), why);
        Assert.Contains(lit.Stable, cross);                                           // the torches' own records lose rule 1
        Assert.DoesNotContain(Ring.Stable, cross);                                    // the rings keep it
        Assert.Contains("in an arrangement no saved state has otherwise", why);
        Assert.True(LoadOrder.AsMadeByLinks(join, out why, out _, null, []), why);    // no state at all

        Assert.False(LoadOrder.AsMadeByLinks(join, out why, out cross, null, [asNow, swapped]));
        Assert.Contains("saved state 2 of 2 has them in another arrangement", why);
        Assert.Empty(cross);
        Assert.False(LoadOrder.AsMadeByLinks(join, out _, out _, null, [nearlySwapped]));  // the matcher's tolerance counts

        // a selective character reset compares the links alone: there, the full torch of fullBoth is the spare's fuel now
        Assert.False(LoadOrder.AsMadeByLinks(join, out why, out _, null, [fullBoth], byPart: true));
        Assert.Contains("saved state 1 of 1", why);
        Assert.True(LoadOrder.AsMadeByLinks(join, out why, out _, null, [asNow, moved], byPart: true), why);

        // with the rings matched: they attach by rule 1, the torches would not
        var outcomes = InstanceMatcher.Match([R(266, Ring, seen: 2), R(267, Ring, seen: 2)],
            new Dictionary<uint, Witness> { [1] = new(fullBoth, true), [2] = new(asNow, true) },
            join.Select(x => I(x.Slot, x.Fields)).ToArray(), null, asMade: true, world: false, crossGroupLookAlikes: cross);
        Assert.Equal((MatchKind.AttachExact, 1), (outcomes[0].Kind, outcomes[0].Item));
        Assert.Equal((MatchKind.AttachExact, 2), (outcomes[1].Kind, outcomes[1].Item));

        // Kiln player storage with its holders unknown is one zone of several links: not relaxed by saved states
        List<(int Slot, uint Id, InstanceFields Fields)> inStorage =
        [
            (266, 501u, Ring),
            (267, 502u, Ring),
            (1024, 600u, lit),
            (1152, 601u, spare),
        ];
        Assert.False(LoadOrder.AsMadeByLinks(inStorage, out why, out _, null, [Entries((266, Ring), (267, Ring), (1024, lit), (1152, spare))]));
        Assert.Contains("differing durability/fuel", why);
    }

    [Fact]
    public void AnUnseenSwapOfLookAlikesBetweenCharacterLinksNeverGivesTwinRingsTheRecordsOfAnotherSavedState()
    {
        // Seeded: saved states that hold three torches of one kind in a worn link, another worn link and the backpack with
        // fuel from a few values, and twin rings swapped between some states. The client comes back as one of them; between
        // its load and the match the torches are reordered unseen. Whenever the holder still counts as made as loaded, every
        // ring record attached goes to the slot its ring had in the state the client came back as.
        var rng = new Random(331_6);
        int[] slots = [256, 264, 10];                       // worn link 0, worn link 1 (beside the rings), the backpack
        int[] fuels = [40, 70, 100];
        int checkedJoins = 0, keptRule1 = 0;
        for (var round = 0; round < 400; round++)
        {
            var count = rng.Next(2, 5);
            var states = new Dictionary<uint, Witness>();
            var ringA = new Dictionary<uint, int>();
            for (uint s = 1; s <= count; s++)
            {
                var flip = rng.Next(2) == 0;
                ringA[s] = flip ? 267 : 266;
                var entries = slots.Select(slot => (slot, Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0,
                    fuel: fuels[rng.Next(fuels.Length)], fuelMax: 100))).ToList();
                entries.Add((266, Ring));
                entries.Add((267, Ring));
                states[s] = new Witness(Entries([.. entries]), true, s);
            }
            uint latest = (uint)count;
            MatchRecord Record(Func<uint, int> slotAt) =>
                new(slotAt(latest), Ring.Stable, latest, Alt: states.Keys.Where(s => s != latest).Select(s => (s, slotAt(s))).ToArray());
            MatchRecord[] records = [Record(s => ringA[s]), Record(s => ringA[s] == 266 ? 267 : 266)];

            var back = (uint)rng.Next(1, count + 1);        // the state the client came back as
            var loaded = states[back].Entries.ToDictionary(e => e.Slot, e => e.Fields);
            var order = slots.OrderBy(_ => rng.Next()).ToArray();
            var now = new Dictionary<int, InstanceFields>(loaded);
            for (var i = 0; i < slots.Length; i++) now[slots[i]] = loaded[order[i]];   // the unseen reordering (maybe none)
            uint id = 100;
            var items = now.OrderBy(kv => kv.Key >= 256 ? 1 : 0).ThenBy(kv => kv.Key)       // the backpack first: an unknown order
                .Select(kv => (kv.Key, id++, kv.Value)).ToList();
            checkedJoins++;
            if (!LoadOrder.AsMadeByLinks(items, out _, out var cross, null, states.Values.Select(w => w.Entries))) continue;
            keptRule1++;
            var outcomes = InstanceMatcher.Match(records, states, items.Select(x => I(x.Item1, x.Item3)).ToArray(), null,
                asMade: true, world: false, crossGroupLookAlikes: cross);
            int[] truth = [ringA[back], ringA[back] == 266 ? 267 : 266];
            for (var r = 0; r < 2; r++)
                if (outcomes[r].Attached)
                    Assert.True(items[outcomes[r].Item].Item1 == truth[r],
                        $"round {round}: ring record {r} attached to slot {items[outcomes[r].Item].Item1}, came back in slot {truth[r]}");
        }
        Assert.True(keptRule1 > 0 && keptRule1 < checkedJoins, $"{keptRule1} of {checkedJoins} joins kept rule 1");
    }

    [Fact]
    public void CrossLinkPossibleFilesTreatsExcludedFingerprintAsNotAsMadeAndJoinWitnessAsUnsettled()
    {
        var consumable = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0);

        // 1. Even if a caller passes a fingerprint in crossGroupLookAlikes with a single live item (e.g. partial view),
        //    PossibleFiles must treat asMade as false for that fingerprint and keep the older twin-bearing save!
        var states = new Dictionary<uint, Witness>
        {
            [1] = Saw(true, (256, consumable), (10, consumable), (266, Ring), (267, Ring)),
            [2] = Saw(true, (256, consumable), (266, Ring), (267, Ring)),
        };
        var rec = new MatchRecord(256, consumable.Stable, 2, Alt: [(1, 256)]);
        var cross = new HashSet<StableFingerprint> { consumable.Stable };
        var outcomes = InstanceMatcher.Match([rec], states, [I(256, consumable), I(266, Ring), I(267, Ring)],
            null, asMade: true, world: false, crossGroupLookAlikes: cross);
        Assert.Equal(MatchKind.SetAside, outcomes[0].Kind);

        // 2. Per-fingerprint settledness on a JoinIdBase witness: join1 had cross-group consumables (slots 10 & 256)
        //    plus single-group twin rings (266 & 267). On a later rejoin with ONLY slot 256 consumable left (Save2),
        //    join1 stays settled for Ring (attaches via Rule 1) and unsettled for consumable (kept in PossibleFiles -> SetAside).
        var joinStates = new Dictionary<uint, Witness>
        {
            [0x80000001] = Saw(true, (10, consumable), (256, consumable), (266, Ring), (267, Ring)),
            [2] = Saw(true, (256, consumable), (266, Ring), (267, Ring)),
        };
        MatchRecord[] recs =
        [
            new(266, Ring.Stable, 2, Alt: [(0x80000001, 266)]),
            new(267, Ring.Stable, 2, Alt: [(0x80000001, 267)]),
            new(256, consumable.Stable, 2, Alt: [(0x80000001, 256)]),
        ];
        var live = new[] { I(256, consumable), I(266, Ring), I(267, Ring) };
        var res = InstanceMatcher.Match(recs, joinStates, live, null, asMade: true, world: false);
        Assert.Equal((MatchKind.AttachExact, 1), (res[0].Kind, res[0].Item));   // Ring@266
        Assert.Equal((MatchKind.AttachExact, 2), (res[1].Kind, res[1].Item));   // Ring@267
        Assert.Equal(MatchKind.SetAside, res[2].Kind);                          // consumable@256 unsettled at join1!
    }

    [Fact]
    public void CombinedTwinRingsPlayerStorageAndCrossLinkDuplicatesAttachRingsAndStorage()
    {
        // Combined case: twin rings in worn Link 1 (266, 267) + Kiln player storage item at 1024 (storage 0, holder 12960)
        // + identical consumables across backpack (10) & worn Link 0 (256) + identical bows across backpack (11) & storage (1025).
        var lantern = Rec.Of(Rec.Can, level: 7, fuel: 80, fuelMax: 100);
        var consumable = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0);
        var bow = Rec.Of(Rec.Bow, level: 9, durability: 150, durabilityMax: 150);
        var holders = new Dictionary<int, EntityId> { [LoadOrder.LinkGroup(1024)] = new(12960) };
        var active = new HashSet<int> { LoadOrder.LinkGroup(1024) };

        List<(int Slot, uint Id, InstanceFields Fields)> join =
        [
            (256, 12555u, consumable),          // link 0
            (266, 12556u, Ring),                // link 1 (twin ring #1)
            (267, 12557u, Ring),                // link 1 (twin ring #2)
            (10, 12553u, consumable),           // backpack, made before the worn links (not the loader's order)
            (11, 12554u, bow),                  // backpack
            (1024, 12962u, lantern),            // storage 0 (restored >400 ids later)
            (1025, 12963u, bow),                // storage 0 (cross-link duplicate of backpack bow)
        ];

        Assert.True(LoadOrder.AsMadeByLinks(join, out var why, out var cross, holders), why);
        Assert.Contains(consumable.Stable, cross);
        Assert.Contains(bow.Stable, cross);
        Assert.DoesNotContain(Ring.Stable, cross);
        Assert.DoesNotContain(lantern.Stable, cross);

        var live = join.Select(x => I(x.Slot, x.Fields)).ToArray();
        var states = W(1, join.Select(x => (x.Slot, x.Fields)).ToArray());
        MatchRecord[] recs =
        [
            R(266, Ring, seen: 1),
            R(267, Ring, seen: 1),
            R(1024, lantern, seen: 1),
            R(1025, bow, seen: 1),
        ];

        var outcomes = InstanceMatcher.Match(recs, states, live, null, asMade: true, world: false,
            activeStorageGroups: active, crossGroupLookAlikes: cross);
        Assert.Equal((MatchKind.AttachExact, 1), (outcomes[0].Kind, outcomes[0].Item));   // Ring@266
        Assert.Equal((MatchKind.AttachExact, 2), (outcomes[1].Kind, outcomes[1].Item));   // Ring@267
        Assert.Equal((MatchKind.AttachExact, 5), (outcomes[2].Kind, outcomes[2].Item));   // Lantern@1024
        Assert.Equal(MatchKind.SetAside, outcomes[3].Kind);                               // Bow@1025 (cross-link!)
    }

    [Fact]
    public void CrossLinkLookAlikeWhyLogIsBoundedWhenManyFingerprintsAndSlotsSpanLinks()
    {
        // 10 distinct cross-group fingerprints (8 worn slots + 8 backpack slots + 2 extra in link 1) plus one
        // fingerprint spanning 10 slots across links: crossGroupLookAlikes must contain ALL 10 fingerprints,
        // while the diagnostic why string stays bounded with "+N more" summaries instead of dumping everything.
        var join = new List<(int Slot, uint Id, InstanceFields Fields)>();
        uint worn = 5030, id = 5000;  // the backpack's items were made first: not the loader's link order
        var expected = new List<StableFingerprint>();
        for (var k = 0; k < 10; k++)
        {
            var f = Rec.Of(new ItemId((uint)(700 + k)), level: 1, durability: 100, durabilityMax: 100);
            expected.Add(f.Stable);
            // Put one in worn links (256 + k: spans link 0 and link 1)
            join.Add((256 + k, worn++, f));
        }
        // Add 10 backpack copies of fingerprint 0 (total 11 slots across links for fp0) plus 1 each for 1..9
        for (var s = 0; s < 10; s++)
            join.Add((s, id++, Rec.Of(new ItemId(700u), level: 1, durability: 100, durabilityMax: 100)));
        for (var k = 1; k < 10; k++)
            join.Add((10 + k, id++, Rec.Of(new ItemId((uint)(700 + k)), level: 1, durability: 100, durabilityMax: 100)));

        Assert.True(LoadOrder.AsMadeByLinks(join, out var why, out var cross), why);
        Assert.Equal(10, cross.Count);
        foreach (var fp in expected) Assert.Contains(fp, cross);
        Assert.Contains("and 6 more", why);
        Assert.Contains("+3 more", why); // 11 slots capped at 8 (+3 more)

        // Differing durability with 11 slots across links also bounds its slot list in why.
        join[^1] = (19, id - 1, Rec.Of(new ItemId(700u), level: 1, durability: 50, durabilityMax: 100));
        // Replace slot 19's item with fp0 (now 12 slots for fp0 with differing durability)
        Assert.False(LoadOrder.AsMadeByLinks(join, out var failWhy, out var failCross));
        Assert.Empty(failCross);
        Assert.Contains("differing durability/fuel", failWhy);
        Assert.Contains("+4 more", failWhy); // 12 slots capped at 8 (+4 more)

        // One fingerprint spanning 6 distinct link groups (backpack + worn links 0..4) bounds its group list at 4 (+2 more).
        var sixGroups = new List<(int Slot, uint Id, InstanceFields Fields)>
        {
            (256, 6000u, Ring), (264, 6001u, Ring), (272, 6002u, Ring),
            (280, 6003u, Ring), (288, 6004u, Ring), (0, 6005u, Ring),
        };
        Assert.True(LoadOrder.AsMadeByLinks(sixGroups, out var groupWhy, out var groupCross), groupWhy);
        Assert.Single(groupCross, Ring.Stable);
        Assert.Contains("+2 more", groupWhy); // 6 groups capped at 4 (+2 more)
    }

    [Fact]
    public void CrossLinkJoinWitnessTransitionsBothDirectionsStaySafe()
    {
        var fullSword = Rec.Of(Rec.Sword, level: 10, durability: 100, durabilityMax: 100);
        var wornSword = Rec.Of(Rec.Sword, level: 10, durability: 50, durabilityMax: 100);
        var bow = Rec.Of(Rec.Bow, level: 5, durability: 100, durabilityMax: 100);
        var wornBow = Rec.Of(Rec.Bow, level: 5, durability: 40, durabilityMax: 100);
        const uint join1 = InstanceMatcher.JoinIdBase | 1u;

        // Direction 1: join1 has X single-group (Settled = true), Save 2 has X cross-group (slots 256 & 10).
        var dir1States = new Dictionary<uint, Witness>
        {
            [join1] = Saw(true, (256, fullSword), (266, Ring), (267, Ring)),
            [2] = Saw(true, (256, fullSword), (10, fullSword), (266, Ring), (267, Ring)),
        };
        MatchRecord[] dir1Recs =
        [
            new(256, fullSword.Stable, 2, Alt: [(join1, 256)]),
            new(266, Ring.Stable, 2, Alt: [(join1, 266)]),
            new(267, Ring.Stable, 2, Alt: [(join1, 267)]),
        ];
        // Live brings Save 2 (cross-group X): X must NOT attach via join1 or Save 2, while twin rings attach.
        var dir1LiveCross = new[] { I(256, fullSword), I(10, fullSword), I(266, Ring), I(267, Ring) };
        var dir1CrossSet = new HashSet<StableFingerprint> { fullSword.Stable };
        var dir1Res = InstanceMatcher.Match(dir1Recs, dir1States, dir1LiveCross, null, asMade: true, world: false,
            crossGroupLookAlikes: dir1CrossSet);
        Assert.Equal(MatchKind.SetAside, dir1Res[0].Kind);
        Assert.Equal((MatchKind.AttachExact, 2), (dir1Res[1].Kind, dir1Res[1].Item));
        Assert.Equal((MatchKind.AttachExact, 3), (dir1Res[2].Kind, dir1Res[2].Item));
        // Live brings join1 (single-group X): X was single-group at join1 AND now -> safe to attach!
        var dir1LiveSingle = new[] { I(256, fullSword), I(266, Ring), I(267, Ring) };
        var dir1SingleRes = InstanceMatcher.Match(dir1Recs, dir1States, dir1LiveSingle, null, asMade: true, world: false);
        Assert.Equal((MatchKind.AttachExact, 0), (dir1SingleRes[0].Kind, dir1SingleRes[0].Item));

        // Mixed cross-group fingerprints: identical Y (Sword) + differing Z (Bow) -> whole holder AsMadeByLinks = false.
        List<(int Slot, uint Id, InstanceFields Fields)> mixed =
        [
            (256, 100u, fullSword),
            (257, 101u, bow),
            (266, 102u, Ring),
            (267, 103u, Ring),
            (10, 98u, fullSword),
            (11, 99u, wornBow),
        ];
        Assert.False(LoadOrder.AsMadeByLinks(mixed, out var mixedWhy, out var mixedCross));
        Assert.Contains("differing durability/fuel", mixedWhy);
        Assert.Empty(mixedCross);

        // Direction 3: join1 had Y identical cross-group + twin rings R; Save 2 has Y worn down (differing dur)
        // and swapped rings R. Live with Save 2 fails whole-holder AsMadeByLinks (rings set aside); live with join1
        // passes AsMadeByLinks with cross={Y} and attaches rings cleanly to join1's slots!
        var dir3States = new Dictionary<uint, Witness>
        {
            [join1] = Saw(true, (256, fullSword), (10, fullSword), (266, Ring), (267, Ring)),
            [2] = Saw(true, (256, wornSword), (10, fullSword), (266, Ring), (267, Ring)),
        };
        MatchRecord[] dir3Rings =
        [
            new(267, Ring.Stable, 2, Alt: [(join1, 266)]), // Ring A: 266 at join1 -> 267 at Save 2
            new(266, Ring.Stable, 2, Alt: [(join1, 267)]), // Ring B: 267 at join1 -> 266 at Save 2
        ];
        // Live = join1 (identical swords): attaches Ring A -> 266, Ring B -> 267!
        List<(int Slot, uint Id, InstanceFields Fields)> liveJoin1 =
            [(256, 200u, fullSword), (266, 201u, Ring), (267, 202u, Ring), (10, 199u, fullSword)];
        Assert.True(LoadOrder.AsMadeByLinks(liveJoin1, out _, out var crossJoin1));
        var rJoin1 = InstanceMatcher.Match(dir3Rings, dir3States, liveJoin1.Select(x => I(x.Slot, x.Fields)).ToArray(),
            null, asMade: true, world: false, crossGroupLookAlikes: crossJoin1);
        Assert.Equal((MatchKind.AttachExact, 1), (rJoin1[0].Kind, rJoin1[0].Item)); // Ring A -> 266
        Assert.Equal((MatchKind.AttachExact, 2), (rJoin1[1].Kind, rJoin1[1].Item)); // Ring B -> 267

        // Live = Save 2 (differing swords): AsMadeByLinks = false -> both rings set aside!
        List<(int Slot, uint Id, InstanceFields Fields)> liveSave2 =
            [(256, 200u, wornSword), (266, 201u, Ring), (267, 202u, Ring), (10, 199u, fullSword)];
        Assert.False(LoadOrder.AsMadeByLinks(liveSave2, out _, out var crossSave2));
        var rSave2 = InstanceMatcher.Match(dir3Rings, dir3States, liveSave2.Select(x => I(x.Slot, x.Fields)).ToArray(),
            null, asMade: false, world: false, crossGroupLookAlikes: crossSave2);
        Assert.Equal(MatchKind.SetAside, rSave2[0].Kind);
        Assert.Equal(MatchKind.SetAside, rSave2[1].Kind);
    }

    // ---- the character loader's link order (GitHub #394, 0.2.0-dev.33.25) ----

    [Fact]
    public void OnlyTheMadeOrderPassesBothLinkChecksHoweverTheItemsTradePlaces()
    {
        // Every way to put the ids of up to 7 items back into the slots of 2 to 4 links, sized every way. The per-link
        // checks alone (distinct fingerprints) pass each order of whole runs of ids, so links can trade all their items, and
        // with links of different sizes some items move and others stay. The loader's link order leaves only the made one.
        int[] linksInLoaderOrder = [256, 264, 0, 304, 312];        // links 0 and 1, the backpack, links 6 and 7
        var layouts = 0;
        for (var mask = 1; mask < 1 << linksInLoaderOrder.Length; mask++)
        {
            var links = linksInLoaderOrder.Where((_, i) => (mask & 1 << i) != 0).ToArray();
            if (links.Length is < 2 or > 4) continue;
            for (var total = links.Length; total <= 7; total++)
                foreach (var sizes in Compositions(total, links.Length))
                {
                    var slots = links.SelectMany((first, l) => Enumerable.Range(first, sizes[l])).ToArray();
                    var made = Enumerable.Range(1, total).Select(i => (uint)i).ToArray();
                    var passLinks = 0;
                    var passOrder = new List<uint[]>();
                    foreach (var ids in Permutations(made))
                    {
                        var items = slots.Select((s, i) => (s, ids[i], new StableFingerprint(new ItemId((uint)(100 + i)), 1, default, 0, 0, default, 0))).ToArray();
                        if (!LoadOrder.AsMadeByLinks(items, out _)) continue;
                        passLinks++;
                        if (LoadOrder.InLoaderOrder(items.Select(x => (x.s, x.Item2)))) passOrder.Add(ids);
                    }
                    Assert.Equal(Enumerable.Range(1, links.Length).Aggregate(1, (a, b) => a * b), passLinks);
                    Assert.Equal(made, Assert.Single(passOrder));
                    layouts++;
                }
        }
        Assert.True(layouts > 300, $"{layouts} layouts");

        static IEnumerable<int[]> Compositions(int total, int parts) =>
            parts == 1 ? [[total]] : Enumerable.Range(1, total - parts + 1)
                .SelectMany(first => Compositions(total - first, parts - 1).Select(rest => rest.Prepend(first).ToArray()));

        static IEnumerable<uint[]> Permutations(uint[] a) =>
            a.Length == 1 ? [a] : a.SelectMany(first => Permutations(a.Where(x => x != first).ToArray()).Select(rest => rest.Prepend(first).ToArray()));
    }

    [Fact]
    public void LinksTheLoaderOrderSaysNothingAboutNeverPassIt()
    {
        Assert.True(LoadOrder.InLoaderOrder([(256, 1u), (264, 2u), (0, 3u), (304, 4u), (384, 5u)]));
        Assert.True(LoadOrder.InLoaderOrder([(0, 3u), (1024, 900u)]));            // player storage is checked apart
        Assert.False(LoadOrder.InLoaderOrder([(0, 1u), (256, 2u)]));              // the backpack before a worn link
        Assert.False(LoadOrder.InLoaderOrder([(0, 2u), (304, 1u)]));              // a later link before the backpack
        Assert.False(LoadOrder.InLoaderOrder([(312, 1u), (304, 2u)]));
        for (var link = 2; link <= 5; link++)
            Assert.False(LoadOrder.InLoaderOrder([(0, 1u), (256 + link * 8, 2u)]), $"link {link}");
    }

    [Fact]
    public void LookAlikesInTwoLinksMadeInTheLoadersOrderKeepRuleOneWhateverTheirWear()
    {
        var lit = Rec.Of(Rec.Can, level: 1, durability: 0, durabilityMax: 0, fuel: 60, fuelMax: 100);
        var spare = lit with { Fuel = 100 };
        List<(int Slot, uint Id, InstanceFields Fields)> join = [(256, 500u, lit), (266, 501u, Ring), (267, 502u, Ring), (10, 503u, spare)];
        var swapped = new[] { new WitnessEntry(256, spare), new WitnessEntry(266, Ring), new WitnessEntry(267, Ring), new WitnessEntry(10, lit) };

        Assert.True(LoadOrder.AsMadeByLinks(join, out var why, out var cross, null, [swapped]), why);
        Assert.Empty(cross);
        Assert.DoesNotContain("excluded", why);

        // The two torches trading places shows: their links are no longer in the loader's order. They lose rule 1 as
        // before, and the holder fails where a saved state has them the other way round.
        List<(int Slot, uint Id, InstanceFields Fields)> traded = [(256, 503u, spare), (266, 501u, Ring), (267, 502u, Ring), (10, 500u, lit)];
        Assert.True(LoadOrder.AsMadeByLinks(traded, out why, out cross, null, [swapped]), why);
        Assert.Equal(lit.Stable, Assert.Single(cross));
        var before = join.Select(i => new WitnessEntry(i.Slot, i.Fields)).ToArray();
        Assert.False(LoadOrder.AsMadeByLinks(traded, out why, out _, null, [before]), why);
    }

    [Fact]
    public void AJoinIdAnEarlierKilnCountsOnFromSaysNothingAboutTheLinkOrder()
    {
        for (uint count = 1; count < 3000; count++)
        {
            var id = InstanceMatcher.JoinIdBase | count | InstanceMatcher.OrderedJoinMark(count);
            Assert.True(InstanceMatcher.IsOrderedJoin(id));
            Assert.False(InstanceMatcher.IsOrderedJoin(InstanceMatcher.JoinIdBase | count));
            // 0.2.0-dev.33.24 takes everything below JoinIdBase as its counter and adds one for each join
            for (uint later = 1; later <= 20; later++)
                Assert.False(InstanceMatcher.IsOrderedJoin(id + later), $"{count}+{later}");
        }
        Assert.False(InstanceMatcher.IsOrderedJoin(0x40000000u | (0x3FFEu << 16) | 1u));  // a save generation
    }
}
