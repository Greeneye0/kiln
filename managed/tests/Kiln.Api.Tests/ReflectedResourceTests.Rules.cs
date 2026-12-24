// SPDX-License-Identifier: MIT
// Field edits with kiln.content's data rules (kiln.internal.resource_rules, ResourceRules): the bytes the edits go on are read
// without rules, every edit of a resource is put through kiln.content with its own number, a refusal names the list, the last
// edit given back tells kiln.content, and a resource its mod registers again is forgotten and put anew. Without the table, or
// when it can't say for a resource, the earlier path (ResourceCopy and a put of the whole bytes) is taken. The composing itself
// is native/services/content/tests/resource_rules_test.cpp's; the fake table here composes the edits alone.
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.Api.Tests;

public partial class ReflectedResourceTests
{
    private static (Guid, uint, uint) KeyOf(Guid g) => (g, FakeGame.ItemHash, 0);

    // A Sword a data rule made heavier (5 instead of 2.5): what the game reads now.
    private void RuleDoublesSwordWeight(FakeRules rules)
    {
        var withRule = FakeGame.Item(id: 0x43108313, stack: 1, weight: 5f, rarity: 3, flag: true, reference: Target, name: "Sword",
            tags: [(7, 10), (8, 20)], extraPower: 99, partX: 5);
        _game.PutOver(55, KeyOf(Sword), withRule);
        rules.WithoutRules[KeyOf(Sword)] = _game.Resources[KeyOf(Sword)];
    }

    [Fact]
    public void With_kiln_content_edits_go_on_the_bytes_without_rules()
    {
        using var rules = new FakeRules(_game, Backend);
        RuleDoublesSwordWeight(rules);
        Assert.Equal(5.0, Res(Sword)["weight"]);                                    // a read is what the game reads, as before

        var result = Res(Sword).Set("stack", 3);

        Assert.True(result.Ok, result.Message);
        Assert.Contains("(was 1)", result.Message);
        var put = Assert.Single(rules.Puts);
        Assert.Equal(_game.Resources[KeyOf(Sword)], put.Original);                  // without the rule's 5
        var edit = Assert.Single(put.Edits);
        Assert.Equal(4u, edit.Offset);
        Assert.Equal(BitConverter.GetBytes(3), edit.Bytes);
        Assert.True(edit.Id > 0);
        Assert.Equal(0, _game.Puts);                                                // nothing put past kiln.content
        Assert.Equal(5.0, Res(Sword).Original("weight"));                           // what was served at the first edit, the rule's 5 in it
        var reads = rules.Reads;

        Assert.True(Res(Sword).Set("weight", 8f).Ok);
        Assert.Equal(2, rules.Puts[^1].Edits.Count);                                // every edit each time, each with its own number
        Assert.Equal(edit.Id, rules.Puts[^1].Edits[0].Id);
        Assert.Equal(reads, rules.Reads);                                           // read with the first edit only
        Assert.Equal(8.0, Res(Sword)["weight"]);
    }

    [Fact]
    public void An_edit_in_a_list_a_rule_replaced_is_refused_naming_it()
    {
        using var rules = new FakeRules(_game, Backend)
        {
            Refuse = "the field lies in the list 'tags', which a data rule replaced: the game reads the rule's list",
        };
        var before = _game.Served(Sword);

        var result = Res(Sword).Set("tags[0].weight", 11);

        Assert.Equal(OverrideStatus.Unavailable, result.Status);
        Assert.Contains("the list 'tags'", result.Message);
        Assert.Empty(Overrides.Active);
        Assert.Equal(before, _game.Served(Sword));
        Assert.Empty(rules.Removes);                                                // kiln.content changed nothing: nothing to put back
    }

    // Original and "(was X)" are what they were before kiln.content composed (33.22): what the resource serves now, rules' values
    // in, until its first edit; from then on what it served at that edit. Before the world (no rule on yet) that is the value
    // without rules, as before.
    [Fact]
    public void Original_is_what_was_served_at_the_first_edit_with_the_rules()
    {
        using var rules = new FakeRules(_game, Backend);
        RuleDoublesSwordWeight(rules);
        Assert.Equal(5.0, Res(Sword).Original("weight"));                           // nobody edited it: what it serves, the rule's 5

        Assert.True(Res(Sword).Set("stack", 3).Ok);                                 // a first edit, of another field
        Assert.Equal(5.0, Res(Sword).Original("weight"));                           // the same before and after it

        for (var call = 0; call < 2; call++)
        {
            var result = Res(Sword).Set("weight", (double)Res(Sword).Original("weight")! * 1.5);
            Assert.True(result.Ok, result.Message);
            Assert.Contains("(was 5)", result.Message);
            Assert.Equal(BitConverter.GetBytes(7.5f), rules.Puts[^1].Edits[^1].Bytes);   // 1.5 times what the game had, both times
        }
        Assert.Equal(_game.Resources[KeyOf(Sword)], rules.Puts[^1].Original);      // kiln.content still composes without the rule
    }

    [Fact]
    public void Original_before_the_world_is_the_value_without_rules_as_before()
    {
        using var rules = new FakeRules(_game, Backend);                           // no rule on it yet: served as the game has it

        Assert.Equal(2.5, Res(Sword).Original("weight"));
        var result = Res(Sword).Set("weight", 4f);

        Assert.True(result.Ok, result.Message);
        Assert.Contains("(was 2.5)", result.Message);
        Assert.Equal(2.5, Res(Sword).Original("weight"));
        Assert.Equal(4.0, Res(Sword)["weight"]);
    }

    // kiln.content refuses an edit and changes nothing: the edits held before are not put again (each put is a new block kiln.assets
    // keeps, and the game would get a new address for the same bytes).
    [Fact]
    public void A_refused_edit_puts_nothing_again()
    {
        using var rules = new FakeRules(_game, Backend);
        Assert.True(Res(Sword).Set("stack", 3).Ok);
        rules.Refuse = "the field lies in the list 'tags', which a data rule replaced: the game reads the rule's list";

        var result = Res(Sword).Set("tags[0].weight", 11);

        Assert.Equal(OverrideStatus.Unavailable, result.Status);
        Assert.Contains("the list 'tags'", result.Message);
        Assert.Equal(2, rules.Puts.Count);                                          // the first edit's, and the refused one
        Assert.Empty(rules.Removes);
        Assert.Equal(3L, Res(Sword)["stack"]);
        Assert.Single(Overrides.Active);
    }

    [Fact]
    public void A_list_kiln_content_cannot_read_refuses_the_edit()
    {
        using var rules = new FakeRules(_game, Backend) { ReadResult = 1, ReadWhy = "the list 'tags' could not be read there" };

        var result = Res(Sword).Set("stack", 3);

        Assert.Equal(OverrideStatus.Unavailable, result.Status);
        Assert.Contains("the list 'tags' could not be read there", result.Message);
        Assert.Empty(rules.Puts);
        Assert.Equal(0, _game.Puts);
        Assert.Empty(Overrides.Active);
    }

    [Fact]
    public void Two_mods_edit_one_resource_and_give_their_fields_back()
    {
        using var rules = new FakeRules(_game, Backend);
        var a = NewMod("a");
        var b = NewMod("b");
        As(a, () => Assert.True(Res(Sword).Set("stack", 3).Ok));
        As(b, () => Assert.True(Res(Sword).Set("weight", 8f).Ok));
        var bs = rules.Puts[^1].Edits[1];

        a.Retire();
        var left = Assert.Single(rules.Puts[^1].Edits);
        Assert.Equal((bs.Id, bs.Offset), (left.Id, left.Offset));                  // b's edit keeps its number
        Assert.Equal(1L, Res(Sword)["stack"]);
        Assert.Equal(8.0, Res(Sword)["weight"]);
        Assert.Empty(rules.Removes);

        b.Retire();
        Assert.Equal(0u, Assert.Single(rules.Removes).Flags);                      // kiln.content decides how long the rules stay
        Assert.Equal(_game.Resources[KeyOf(Sword)], _game.Served(Sword));
        Assert.Empty(Overrides.Active);
    }

    [Fact]
    public void When_kiln_content_cannot_say_the_served_bytes_are_copied_as_before()
    {
        using var rules = new FakeRules(_game, Backend) { ReadResult = 3 };      // a type outside its reflection, say

        Assert.True(Res(Sword).Set("stack", 3).Ok);

        Assert.Empty(rules.Puts);
        Assert.Equal(1, _game.Puts);
        Assert.Equal(3L, Res(Sword)["stack"]);
    }

    [Fact]
    public void A_resource_its_mod_registers_again_is_forgotten_and_put_anew()
    {
        using var rules = new FakeRules(_game, Backend);
        var maker = NewMod("maker");
        var other = NewMod("other");
        _game.Register(1, Made, MadeItem());
        As(other, () => Edit(false, "stack", 20));
        Assert.Single(rules.Puts);

        maker.Retire();
        _game.Revoke(1);
        maker = NewMod("maker");
        _game.Register(2, Made, MadeItem(12, "Again"));
        Events.Post(new ModReloadedEvent("maker", "1.1.0", true, []));

        Assert.Equal(1u, Assert.Single(rules.Removes).Flags);                      // forgotten: its record goes now
        Assert.Equal(MadeItem(12, "Again"), rules.Puts[^1].Original);
        Assert.Equal(20L, Res(Made)["stack"]);
        Assert.Equal("Again", Res(Made)["name"]);
        other.Retire();
        maker.Retire();
    }

    // A pack section's code runs under kiln.content's store lock (Content.RegisterSection: a mod's section reads a field's Original
    // to scale it, say) while another thread sets a field. Overrides takes the store lock before its Gate, so neither waits for the
    // other for ever: the section's read goes through, then the other thread's change.
    [Fact]
    public void A_pack_section_reading_a_field_while_another_thread_sets_one_does_not_wait_for_ever()
    {
        using var rules = new FakeRules(_game, Backend) { StoreWait = TimeSpan.FromSeconds(3) };
        var mod = NewMod("setter");
        var sword = As(mod, () => Res(Sword));
        OverrideResult? set = null;
        var setter = new Thread(() => set = sword.Set("stack", 5));
        using (rules.SectionRuns())                                                // this thread: a section's code, under the store lock
        {
            setter.Start();
            Assert.True(rules.Waiting.Wait(TimeSpan.FromSeconds(10)));             // the other thread waits for the store lock now
            Assert.Equal(1L, Res(Sword).Original("stack"));                         // Overrides' Gate, under the store lock
        }
        Assert.True(setter.Join(TimeSpan.FromSeconds(20)));
        Assert.False(rules.StoreWaitTimedOut, "Overrides waited for kiln.content's store lock while it held its Gate");
        Assert.True(set!.Ok, set.Message);
        Assert.Equal(5L, Res(Sword)["stack"]);
        mod.Retire();
    }

    // A mod's Claim apply writes content (a Content write takes kiln.content's store lock) while a Set runs on another thread. Before
    // 1.0 a Set never took the store lock; now it takes it and Overrides' Gate without waiting for one while it holds the other, so
    // neither thread waits for ever.
    [Fact]
    public void A_claim_writing_content_while_another_thread_sets_a_field_does_not_wait_for_ever()
    {
        using var rules = new FakeRules(_game, Backend) { StoreWait = TimeSpan.FromSeconds(3) };
        var claimer = NewMod("claimer");
        var setter = NewMod("setter");
        var sword = As(setter, () => Res(Sword));
        OverrideResult? set = null;
        var other = new Thread(() => set = sword.Set("stack", 5));
        var claim = As(claimer, () => Overrides.Claim("claimer:content", () =>
        {
            other.Start();                                                         // takes the store lock, then wants Gate
            Assert.True(rules.HoldTaken.Wait(TimeSpan.FromSeconds(10)));
            Thread.Sleep(100);
            rules.ContentWrite();                                                  // the apply's Content write: the store lock
        }, () => { }));
        Assert.True(other.Join(TimeSpan.FromSeconds(20)));
        Assert.False(rules.StoreWaitTimedOut, "a Set held kiln.content's store lock while it waited for Overrides' Gate");
        Assert.True(claim.Ok, claim.Message);
        Assert.True(set!.Ok, set.Message);
        Assert.Equal(5L, Res(Sword)["stack"]);
        claimer.Retire();
        setter.Retire();
    }

    // The same with a field set inside the Claim's apply (a buff that changes a resource while it is claimed): it takes the store
    // lock while this thread holds Gate, so the other thread's Set must not hold the store lock while it waits for Gate.
    [Fact]
    public void A_field_set_in_a_claim_while_another_thread_sets_one_does_not_wait_for_ever()
    {
        using var rules = new FakeRules(_game, Backend) { StoreWait = TimeSpan.FromSeconds(3) };
        var claimer = NewMod("claimer");
        var setter = NewMod("setter");
        var sword = As(setter, () => Res(Sword));
        var shield = As(claimer, () => Res(Shield));
        OverrideResult? set = null, inner = null;
        var other = new Thread(() => set = sword.Set("stack", 5));
        var claim = As(claimer, () => Overrides.Claim("claimer:buff", () =>
        {
            other.Start();
            Assert.True(rules.HoldTaken.Wait(TimeSpan.FromSeconds(10)));
            Thread.Sleep(100);
            inner = shield.Set("stack", 7);
        }, () => shield.Restore("stack")));
        Assert.True(other.Join(TimeSpan.FromSeconds(20)));
        Assert.False(rules.StoreWaitTimedOut, "a Set held kiln.content's store lock while it waited for Overrides' Gate");
        Assert.True(claim.Ok, claim.Message);
        Assert.True(inner!.Ok, inner.Message);
        Assert.True(set!.Ok, set.Message);
        Assert.Equal(7L, Res(Shield)["stack"]);
        Assert.Equal(5L, Res(Sword)["stack"]);
        claimer.Retire();
        setter.Retire();
        Assert.Empty(Overrides.Active);
    }

    // A pack section's code holds the store lock and uses Overrides while another thread's Claim apply sets a field: that Set
    // would wait for the store lock while it holds Gate, which the section waits for. It is refused (nothing changed) instead of
    // waiting, the apply ends, and the section goes on.
    [Fact]
    public void A_field_set_in_a_claim_while_a_pack_section_waits_for_overrides_is_refused_not_waited_for()
    {
        using var rules = new FakeRules(_game, Backend) { StoreWait = TimeSpan.FromSeconds(3) };
        var claimer = NewMod("claimer");
        var shield = As(claimer, () => Res(Shield));
        var before = Res(Shield)["stack"];
        var inApply = new ManualResetEventSlim();
        OverrideResult? claim = null, inner = null;
        var other = new Thread(() => claim = As(claimer, () => Overrides.Claim("claimer:buff", () =>
        {
            inApply.Set();
            inner = shield.Set("stack", 7);
        }, () => { })));
        bool released;
        using (rules.SectionRuns())                                                // this thread: a section's code, under the store lock
        {
            other.Start();
            Assert.True(inApply.Wait(TimeSpan.FromSeconds(10)));
            released = Overrides.Release("section:probe");                         // Overrides' Gate: the Claim holds it
        }
        Assert.True(other.Join(TimeSpan.FromSeconds(20)));
        Assert.False(rules.StoreWaitTimedOut, "a Set in a Claim's apply waited for the store lock a pack section held while it waited for Overrides");
        Assert.False(released);
        Assert.True(claim!.Ok, claim.Message);
        Assert.Equal(OverrideStatus.Unavailable, inner!.Status);
        Assert.Contains("waits for Overrides", inner.Message);
        Assert.Equal(before, Res(Shield)["stack"]);
        Assert.Empty(rules.Puts);
        claimer.Retire();
    }

    // Coordinator, December 20 (REVIEW-B3 H'): every field change refused inside a Claim's apply (a Set, a Restore, a resource's
    // RestoreAll, Overrides.RestoreAll) answers as a refusal of Set does and leaves one warning in kiln.log that names the resource,
    // the field and the reason; nothing changes. A give-back of a field the mod does not hold answers false, unlogged, as always.
    [Fact]
    public void Field_changes_refused_inside_a_claim_each_log_one_line_naming_the_resource_and_the_field()
    {
        using var rules = new FakeRules(_game, Backend) { StoreWait = TimeSpan.FromSeconds(3) };
        var claimer = NewMod("claimer");
        var shield = As(claimer, () => Res(Shield));
        Assert.True(As(claimer, () => shield.Set("stack", 7)).Ok);
        var puts = rules.Puts.Count;
        var inApply = new ManualResetEventSlim();
        OverrideResult? claim = null, set = null;
        bool restored = true, notHeld = true;
        int resourceAll = -1, all = -1;
        var other = new Thread(() => claim = As(claimer, () => Overrides.Claim("claimer:buff", () =>
        {
            inApply.Set();
            set = shield.Set("weight", 9f);
            restored = shield.Restore("stack");
            notHeld = shield.Restore("rarity");
            resourceAll = shield.RestoreAll();
            all = Overrides.RestoreAll();                                          // its fields stay; "claimer:buff" is given back
        }, () => { })));
        using (rules.SectionRuns())                                                // this thread: a section's code, under the store lock
        {
            other.Start();
            Assert.True(inApply.Wait(TimeSpan.FromSeconds(10)));
            Overrides.Release("section:probe");                                    // Overrides' Gate: the Claim holds it
        }
        Assert.True(other.Join(TimeSpan.FromSeconds(20)));
        Assert.False(rules.StoreWaitTimedOut, "a change in a Claim's apply waited for the store lock a pack section held while it waited for Overrides");
        Assert.True(claim!.Ok, claim.Message);
        Assert.Equal(OverrideStatus.Unavailable, set!.Status);
        Assert.StartsWith($"weight of Test::Item {Shield} was not changed for mod 'claimer': ", set.Message);
        Assert.False(restored);
        Assert.False(notHeld);
        Assert.Equal(0, resourceAll);
        Assert.Equal(1, all);
        string[] lines;
        lock (Backend.Lines) lines = Backend.Lines.Where(l => l.Contains("waits for Overrides", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, lines.Length);                                             // one per refused change, none for "rarity"
        Assert.Equal($"Warn: overrides: {set.Message}", lines[0]);
        Assert.All(lines[1..], l => Assert.StartsWith($"Warn: overrides: stack of Test::Item {Shield} was not given back: another thread runs", l));
        Assert.Equal(7L, Res(Shield)["stack"]);                                     // nothing changed
        Assert.Equal(puts, rules.Puts.Count);
        Assert.Empty(rules.Removes);
        Assert.Equal("stack = 7", Assert.Single(Overrides.Active).Detail);
        claimer.Retire();
    }

    // The same for Kiln's own Rebase, if a ModReloadedEvent is raised inside a Claim's apply: the claims on the resource a mod
    // registered again stay on the bytes from before (as before 1.0, where a field claim hid what the mod registered), named.
    [Fact]
    public void A_rebase_refused_inside_a_claim_names_the_fields_it_leaves()
    {
        using var rules = new FakeRules(_game, Backend) { StoreWait = TimeSpan.FromSeconds(3) };
        var maker = NewMod("maker");
        var editor = NewMod("editor");
        _game.Register(1, Made, MadeItem());
        As(editor, () => Edit(false, "stack", 20));
        maker.Retire();
        _game.Revoke(1);
        maker = NewMod("maker");
        _game.Register(2, Made, MadeItem(12, "Again"));
        var puts = rules.Puts.Count;
        var inApply = new ManualResetEventSlim();
        OverrideResult? claim = null;
        var other = new Thread(() => claim = As(editor, () => Overrides.Claim("editor:reload", () =>
        {
            inApply.Set();
            Events.Post(new ModReloadedEvent("maker", "1.1.0", true, []));
        }, () => { })));
        using (rules.SectionRuns())
        {
            other.Start();
            Assert.True(inApply.Wait(TimeSpan.FromSeconds(10)));
            Overrides.Release("section:probe");
        }
        Assert.True(other.Join(TimeSpan.FromSeconds(20)));
        Assert.False(rules.StoreWaitTimedOut);
        Assert.True(claim!.Ok, claim.Message);
        Assert.True(Backend.Logged($"Warn: overrides: stack of Test::Item {Made} stays on the bytes from before the resource was registered again: another thread runs"));
        Assert.Equal(puts, rules.Puts.Count);
        Assert.Empty(rules.Removes);
        editor.Retire();
        maker.Retire();
    }

    private sealed class HangValue(ManualResetEventSlim entered, ManualResetEventSlim release, string text)
    {
        public override string ToString()
        {
            entered.Set();
            if (!release.Wait(Held)) throw new TimeoutException("test did not release HangValue");
            return text;
        }
    }

    private sealed class HangFormattable(ManualResetEventSlim entered, ManualResetEventSlim release, string text) : IFormattable
    {
        public string ToString(string? format, IFormatProvider? formatProvider)
        {
            entered.Set();
            if (!release.Wait(Held)) throw new TimeoutException("test did not release HangFormattable");
            return text;
        }

        public override string ToString() => ToString(null, null);
    }

    private sealed class CustomTextValue(string text)
    {
        public override string ToString() => text;
    }

    private sealed class ThrowingToStringValue
    {
        public override string ToString() => throw new InvalidOperationException("boom from ToString");
    }

    [Fact]
    public void A_blocking_value_ToString_in_Set_does_not_hold_the_store_lock_or_Overrides_Gate()
    {
        using var rules = new FakeRules(_game, Backend) { StoreWait = TimeSpan.FromMilliseconds(500) };
        var modA = NewMod("hang-a");
        var modB = NewMod("other-b");
        try
        {
            var sword = As(modA, () => Res(Sword));
            var shield = As(modB, () => Res(Shield));

            foreach (var (field, makeValue, expectedMessage, setVal) in new (string, Func<ManualResetEventSlim, ManualResetEventSlim, object>, string, int)[]
            {
                ("stack", (e, r) => new HangValue(e, r, "42"), "stack takes a whole number, not 42", 9),
                ("weight", (e, r) => new HangFormattable(e, r, "bad-float"), "weight takes a number, not bad-float", 10),
                ("reference", (e, r) => new HangValue(e, r, "not-a-guid"), "reference takes a GUID (or its text), not not-a-guid", 11),
            })
            {
                using var entered = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                Exception? caught = null;
                var val = makeValue(entered, release);
                var setter = new Thread(() =>
                {
                    try { sword.Set(field, val); }
                    catch (Exception ex) { caught = ex; }
                });
                setter.Start();
                try
                {
                    Assert.True(entered.Wait(Through), $"Set({field}) did not call value formatting");
                    // Another thread must get through both kiln.content's store lock and Overrides.Gate within 1 s.
                    OverrideResult? otherResult = null;
                    var otherDone = Task.Run(() =>
                    {
                        rules.ContentWrite();
                        _ = Overrides.HolderOf("any");
                        otherResult = shield.Set("stack", setVal);
                    });
                    Assert.True(otherDone.Wait(Through),
                        $"Set({field}) held kiln.content's store lock or Overrides.Gate across value formatting");
                    Assert.False(rules.StoreWaitTimedOut, $"Set({field}) held kiln.content's store lock across value formatting");
                    Assert.True(otherResult!.Ok, otherResult.Message);
                }
                finally
                {
                    release.Set();
                    Assert.True(setter.Join(Through));
                }
                var argEx = Assert.IsType<ArgumentException>(caught);
                Assert.Equal(expectedMessage, argEx.Message);
            }
        }
        finally
        {
            modA.Retire();
            modB.Retire();
        }
    }

    [Fact]
    public void A_custom_value_refusal_preserves_exact_messages_and_exceptions()
    {
        using var rules = new FakeRules(_game, Backend);
        var mod = NewMod("custom-val");
        try
        {
            var sword = As(mod, () => Res(Sword));
            Assert.Equal("stack takes a whole number, not 42",
                Assert.Throws<ArgumentException>(() => sword.Set("stack", new CustomTextValue("42"))).Message);
            Assert.Equal("rarity takes a whole number or a name, not Rare",
                Assert.Throws<ArgumentException>(() => sword.Set("rarity", new CustomTextValue("Rare"))).Message);
            Assert.Equal($"reference takes a GUID (or its text), not {Target}",
                Assert.Throws<ArgumentException>(() => sword.Set("reference", new CustomTextValue(Target.ToString()))).Message);
            Assert.Equal("flag is a bool: true, false, 0 or 1",
                Assert.Throws<ArgumentException>(() => sword.Set("flag", new ThrowingToStringValue())).Message);
            Assert.Equal("boom from ToString",
                Assert.Throws<InvalidOperationException>(() => sword.Set("stack", new ThrowingToStringValue())).Message);
            var ok = sword.Set("reference", Target.ToByteArray());
            Assert.True(ok.Ok, ok.Message);
        }
        finally { mod.Retire(); }
    }

    // What the reads see is published with every change. That must cost by what the change touched, not by everything that is
    // claimed: a mod sets its thousands of fields one by one while the game loads. Measured in bytes allocated, which a slow
    // machine doesn't change.
    [Fact]
    public void A_change_costs_by_what_it_touches_not_by_all_claims()
    {
        var mod = NewMod("many");
        try
        {
            var sword = As(mod, () => Res(Sword));
            long Cost() => Enumerable.Range(0, 5).Min(_ => As(mod, () =>
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var set = sword.Set("stack", 5);
                var claim = Overrides.Claim("many:probe", () => { }, () => { });
                var released = Overrides.Release("many:probe");
                var cost = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.True(set.Ok && claim.Ok && released);
                return cost;
            }));
            Cost();
            var few = Cost();

            const int resources = 2000;
            string[] fields = ["stack", "weight", "rarity", "flag", "reference"];
            object[] values = [3, 7f, 2, false, Shield];
            var ids = Enumerable.Range(0, resources).Select(_ => Guid.NewGuid()).ToList();
            foreach (var id in ids)
                _game.Resources[KeyOf(id)] = FakeGame.Item(id: 1, stack: 1, weight: 2.5f, rarity: 3, flag: true, reference: Target, name: "Many",
                    tags: [], extraPower: null, partX: null);
            As(mod, () =>
            {
                foreach (var id in ids)
                {
                    var r = Res(id);
                    for (var i = 0; i < fields.Length; i++) Assert.True(r.Set(fields[i], values[i]).Ok);
                }
            });

            Assert.Equal(resources * fields.Length + 1, Overrides.Active.Count);
            Assert.Equal("many", Res(ids[^1]).HeldBy("weight"));
            Assert.Equal(2.5, Res(ids[0]).Original("weight"));
            var many = Cost();
            Assert.True(many < few + 64 * 1024, $"a change allocates {few} bytes with one field claimed and {many} with {resources * fields.Length}");
        }
        finally { mod.Retire(); }
        Assert.Empty(Overrides.Active);
    }

    // The limits of the tests that hold a handler on another thread: it stays held for Held at most (a failed test never hangs
    // the run), and what must not wait for it has Through. On a slow machine that comes late; held up, it never comes.
    private static readonly TimeSpan Held = TimeSpan.FromSeconds(60), Through = TimeSpan.FromSeconds(30);

    [Fact]
    public void Pure_reads_do_not_block_on_Overrides_Gate_during_a_Claim_apply_or_restore()
    {
        using var rules = new FakeRules(_game, Backend) { StoreWait = TimeSpan.FromSeconds(3) };
        var modA = NewMod("claim-a");
        try
        {
            var sword = As(modA, () => Res(Sword));
            Assert.True(sword.Set("stack", 5).Ok);

            using var inApply = new ManualResetEventSlim();
            using var releaseApply = new ManualResetEventSlim();
            using var inRestore = new ManualResetEventSlim();
            using var releaseRestore = new ManualResetEventSlim();

            OverrideResult? claimResult = null;
            var claimer = new Thread(() => claimResult = As(modA, () => Overrides.Claim("claim-a:hold",
                () =>
                {
                    inApply.Set();
                    if (!releaseApply.Wait(Held)) throw new TimeoutException("test did not release apply");
                },
                () =>
                {
                    inRestore.Set();
                    if (!releaseRestore.Wait(Held)) throw new TimeoutException("test did not release restore");
                })));
            claimer.Start();
            try
            {
                Assert.True(inApply.Wait(Through), "Claim did not enter apply");
                string? holder = null, fieldHolder = null;
                IReadOnlyList<OverrideInfo>? active = null;
                object? original = null;
                var readDone = Task.Run(() =>
                {
                    using (rules.SectionRuns())
                    {
                        holder = Overrides.HolderOf("claim-a:hold");
                        active = Overrides.Active;
                        fieldHolder = Res(Sword).HeldBy("stack");
                        original = Res(Sword).Original("stack");
                    }
                });
                Assert.True(readDone.Wait(Through),
                    "Pure Overrides reads blocked on Overrides.Gate while Claim.apply was running");
                Assert.False(rules.StoreWaitTimedOut);
                Assert.Equal("claim-a", holder);
                Assert.Equal("claim-a", fieldHolder);
                Assert.Equal(1L, original);
                Assert.Contains(active!, i => i.Target == "claim-a:hold");
                Assert.Contains(active!, i => i.Detail == "stack = 5");
            }
            finally
            {
                releaseApply.Set();
                Assert.True(claimer.Join(Through));
            }
            Assert.True(claimResult!.Ok, claimResult.Message);

            var released = false;
            var releaser = new Thread(() => released = As(modA, () => Overrides.Release("claim-a:hold")));
            releaser.Start();
            try
            {
                Assert.True(inRestore.Wait(Through), "Release did not enter restore");
                string? holder = "stale", fieldHolder = null;
                IReadOnlyList<OverrideInfo>? active = null;
                object? original = null;
                var readDone = Task.Run(() =>
                {
                    holder = Overrides.HolderOf("claim-a:hold");
                    active = Overrides.Active;
                    fieldHolder = Res(Sword).HeldBy("stack");
                    original = Res(Sword).Original("stack");
                });
                Assert.True(readDone.Wait(Through),
                    "Pure Overrides reads blocked on Overrides.Gate while Claim.restore was running");
                Assert.Null(holder);
                Assert.Equal("claim-a", fieldHolder);
                Assert.Equal(1L, original);
                Assert.DoesNotContain(active!, i => i.Target == "claim-a:hold");
                Assert.Contains(active!, i => i.Detail == "stack = 5");
            }
            finally
            {
                releaseRestore.Set();
                Assert.True(releaser.Join(Through));
            }
            Assert.True(released);
        }
        finally { modA.Retire(); }
    }

    private sealed partial class FakeGame
    {
        /// <summary>An override of another owner (a data rule's bytes, say), as kiln.assets serves it.</summary>
        public void PutOver(ulong owner, (Guid, uint, uint) key, byte[] bytes) => Place(owner, key, bytes, 2);

        public void TakeOff(ulong owner, (Guid, uint, uint) key) => Overrides.RemoveAll(o => o.Owner == owner && o.Key == key);

        internal static (Guid, uint, uint) Key(nint key)
        {
            var bytes = new byte[16];
            Marshal.Copy(key, bytes, 0, 16);
            return (new Guid(bytes), (uint)Marshal.ReadInt32(key, 16), (uint)Marshal.ReadInt32(key, 20));
        }
    }

    // kiln.internal.resource_rules over the fake kiln.assets: read gives the bytes without rules (WithoutRules, else what is
    // served; of a resource with edits, those bytes with its edits), put serves the original with the edits for the owner. put,
    // remove and hold take a store lock (recursive, as kiln.content's): a wait longer than StoreWait gives up and says so.
    [Fact]
    public void Reads_use_resource_rules_copy_only_when_a_list_lies_outside_the_resource()
    {
        using var rules = new FakeRules(_game, Backend);
        using var memory = _game.NearMemory();
        var original = _game.Resources[(Sword, FakeGame.ItemHash, 0)].ToArray();
        var r = Res(Sword);

        // Untouched resource: fast path never touches ResourceRules.Copy or MemoryReads.
        Assert.Equal(7L, r["tags[0].id"]);
        Assert.Equal(0, rules.Copies);
        Assert.Equal(0, _game.MemoryReads);

        // Rule moves tags outside the resource; ResourceRules.Copy supplies the served inlined copy.
        _game.RuleSetsTags(Sword, (7, 10), (8, 20), (9, 30));
        var inlined = ResourceCopy.Read(r.Id, r.Type, out _)!;
        _game.MemoryReads = 0;
        rules.WithRules[(Sword, FakeGame.ItemHash, 0)] = inlined;

        Assert.Equal(new long[] { 7, 8, 9 }, r.GetAll<long>("tags", "id"));
        Assert.Equal(9L, r["tags[2].id"]);
        Assert.Equal(2, rules.Copies);
        Assert.Equal(0, _game.MemoryReads);

        // Rule taken back: subsequent reads return to the fast path without calling Copy again.
        _game.RestoreRaw(Sword, original);
        rules.WithRules.Remove((Sword, FakeGame.ItemHash, 0));
        Assert.Equal(new long[] { 7, 8 }, r.GetAll<long>("tags", "id"));
        Assert.Equal(2, rules.Copies);
    }

    private sealed class FakeRules : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadFn(nint key, nint buffer, nuint capacity, nint outLength, nint why, nuint whyCap);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PutFn(ulong owner, nint key, nint original, nuint length, nint edits, nuint count, nint why, nuint whyCap);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RemoveFn(ulong owner, nint key, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void LockFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AskFn();

        private readonly object _store = new();
        public TimeSpan StoreWait = TimeSpan.FromSeconds(30);
        public bool StoreWaitTimedOut;
        public readonly ManualResetEventSlim Waiting = new();                      // a thread waits for the store lock
        public readonly ManualResetEventSlim HoldTaken = new();                    // a hold (Overrides) got the store lock

        private bool EnterStore()
        {
            if (Monitor.TryEnter(_store)) return true;
            Waiting.Set();
            if (Monitor.TryEnter(_store, StoreWait)) return true;
            StoreWaitTimedOut = true;
            return false;
        }

        private void ExitStore()
        {
            if (Monitor.IsEntered(_store)) Monitor.Exit(_store);
        }

        private void HoldStore()
        {
            if (EnterStore()) HoldTaken.Set();
        }

        /// <summary>A Content write: it takes the store lock and lets it go.</summary>
        public void ContentWrite()
        {
            if (EnterStore()) ExitStore();
        }

        /// <summary>This thread runs as a pack section's code does: under the store lock, until disposed.</summary>
        public IDisposable SectionRuns()
        {
            Monitor.Enter(_store);
            return new Section(this);
        }

        private sealed class Section(FakeRules rules) : IDisposable
        {
            public void Dispose() => rules.ExitStore();
        }

        public sealed record Edit(ulong Id, uint Offset, byte[] Bytes);
        public sealed record Put(ulong Owner, (Guid, uint, uint) Key, byte[] Original, List<Edit> Edits);

        private readonly FakeGame _game;
        private readonly nint _table;
        private readonly List<Delegate> _keep = [];
        private readonly FakeServiceRegistration _registration;
        private readonly Dictionary<(Guid, uint, uint), byte[]> _clean = new();

        public readonly Dictionary<(Guid, uint, uint), byte[]> WithoutRules = new();
        public readonly Dictionary<(Guid, uint, uint), byte[]> WithRules = new();
        public readonly List<Put> Puts = [];
        public readonly List<(ulong Owner, (Guid, uint, uint) Key, uint Flags)> Removes = [];
        public int Reads;
        public int Copies;
        public int ReadResult;          // not 0: read answers this, with ReadWhy
        public int CopyResult;          // not 0: copy answers this, with CopyWhy
        public string ReadWhy = "";
        public string CopyWhy = "";
        public string? Refuse;          // put refuses with this

        public FakeRules(FakeGame game, FakeBackend backend)
        {
            _game = game;
            var size = Marshal.SizeOf<ResourceRules.Table>();
            _table = Marshal.AllocHGlobal(size);
            Marshal.WriteInt32(_table, 0, size);
            Marshal.WriteInt32(_table, 4, (int)ResourceRules.Version);
            Bind("Read", new ReadFn(Read));
            Bind("Put", new PutFn(PutCall));
            Bind("Remove", new RemoveFn(Remove));
            Bind("Copy", new ReadFn(CopyCall));
            Bind("Hold", new LockFn(HoldStore));
            Bind("Release", new LockFn(ExitStore));
            Bind("TryHold", new AskFn(() => Monitor.TryEnter(_store) ? 1 : 0));
            Bind("HeldHere", new AskFn(() => Monitor.IsEntered(_store) ? 1 : 0));
            _registration = new FakeServiceRegistration(backend.Tables, ResourceRules.Name, _table);
        }

        private void Bind(string member, Delegate fn)
        {
            _keep.Add(fn);
            Marshal.WriteIntPtr(_table, (int)Marshal.OffsetOf<ResourceRules.Table>(member), Marshal.GetFunctionPointerForDelegate(fn));
        }

        private static void Say(nint why, nuint cap, string text)
        {
            if (why == 0 || cap == 0) return;
            var b = System.Text.Encoding.UTF8.GetBytes(text);
            var n = Math.Min(b.Length, (int)cap - 1);
            Marshal.Copy(b, 0, why, n);
            Marshal.WriteByte(why, n, 0);
        }

        private int Read(nint key, nint buffer, nuint capacity, nint outLength, nint why, nuint whyCap)
        {
            Reads++;
            if (ReadResult != 0)
            {
                Say(why, whyCap, ReadWhy);
                return ReadResult;
            }
            var k = FakeGame.Key(key);
            var bytes = _clean.GetValueOrDefault(k) ?? WithoutRules.GetValueOrDefault(k) ?? _game.ServedAt(k).Bytes;
            if (bytes == null) return 2;
            Marshal.WriteIntPtr(outLength, bytes.Length);
            if (capacity < (nuint)bytes.Length) return 5;
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            return 0;
        }

        private int CopyCall(nint key, nint buffer, nuint capacity, nint outLength, nint why, nuint whyCap)
        {
            Copies++;
            if (CopyResult != 0)
            {
                Say(why, whyCap, CopyWhy);
                return CopyResult;
            }
            var k = FakeGame.Key(key);
            var bytes = WithRules.GetValueOrDefault(k) ?? _game.ServedAt(k).Bytes;
            if (bytes == null) return 2;
            Marshal.WriteIntPtr(outLength, bytes.Length);
            if (capacity < (nuint)bytes.Length) return 5;
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            return 0;
        }

        private int PutCall(ulong owner, nint key, nint original, nuint length, nint edits, nuint count, nint why, nuint whyCap)
        {
            if (!EnterStore())
            {
                Say(why, whyCap, "the store lock stayed taken");
                return 4;
            }
            try { return PutLocked(owner, key, original, length, edits, count, why, whyCap); }
            finally { ExitStore(); }
        }

        private int PutLocked(ulong owner, nint key, nint original, nuint length, nint edits, nuint count, nint why, nuint whyCap)
        {
            var k = FakeGame.Key(key);
            var bytes = new byte[(int)length];
            Marshal.Copy(original, bytes, 0, bytes.Length);
            var list = new List<Edit>();
            for (var i = 0; i < (int)count; i++)
            {
                var row = edits + i * 24;
                var e = new byte[Marshal.ReadInt32(row, 12)];
                Marshal.Copy(Marshal.ReadIntPtr(row, 16), e, 0, e.Length);
                list.Add(new Edit((ulong)Marshal.ReadInt64(row, 0), (uint)Marshal.ReadInt32(row, 8), e));
            }
            Puts.Add(new Put(owner, k, bytes, list));
            if (Refuse != null)
            {
                Say(why, whyCap, Refuse);
                return 1;
            }
            var served = (byte[])bytes.Clone();
            foreach (var e in list) e.Bytes.CopyTo(served, (int)e.Offset);
            _game.PutOver(owner, k, served);
            _clean[k] = served;
            return 0;
        }

        private int Remove(ulong owner, nint key, uint flags)
        {
            if (!EnterStore()) return 4;
            try
            {
                var k = FakeGame.Key(key);
                Removes.Add((owner, k, flags));
                _game.TakeOff(owner, k);
                _clean.Remove(k);
                return 0;
            }
            finally { ExitStore(); }
        }

        public void Dispose()
        {
            _registration.Dispose();
            Marshal.FreeHGlobal(_table);
            GC.KeepAlive(_keep);
        }
    }
}
