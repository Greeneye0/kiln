// SPDX-License-Identifier: MIT
// 0.2.0-dev.32.37, the More Spells lane F primitives: buff tags (BuffTags, RemoveBuffsTagged, EffectBlock.Cleanses, StatusBlock.Tags,
// blocks/*.json "buffTags"), the hit-dealt trigger (Abilities.OnHitDealtWhile, StatusBlock.OnHitDealt), healing received
// (Combat.AddHealingReceived, Abilities.AddHealingReceivedWhile, Stat.HealingReceived) and the attack kinds of a hit.
using System.Text.Json;
using Xunit;

namespace Kiln.Blocks.Tests;

[Collection("status-primitives")]
public sealed class StatusPrimitivesTests : IDisposable
{
    private static readonly EntityId Player = new(7), Wolf = new(5000), Other = new(5001);

    public StatusPrimitivesTests()
    {
        HealingReceivedRuntime.Subscribes = false;
        BuffTags.NameOverride = _ => null;
    }

    public void Dispose()
    {
        BuffTags.NameOverride = null;
        BuffHealing.BuffsOverride = null;
        HealingReceivedRuntime.AttributeOverride = null;
        StatusHooks.RunOverride = null;
    }

    // ---- buff tags ------------------------------------------------------------------------------------------------

    [Fact]
    public void Kilns_table_tags_the_games_buffs_from_their_data()
    {
        Assert.Equal([BuffTag.Poison], BuffTags.Of(0x5f425faf));                      // Poisoned
        Assert.Equal([BuffTag.Poison], BuffTags.Of(0x5ac4f364));                      // Hemotoxin
        Assert.Equal([BuffTag.Frost, BuffTag.Slow], BuffTags.Of(0x5f5d2f5c));         // Frost Slow: name and Movement_Mod
        Assert.Equal([BuffTag.Fire], BuffTags.Of(0x25e2886a));                        // Burning
        Assert.Equal([BuffTag.Bleed], BuffTags.Of(0x741a5d15));                       // Bleeding
        Assert.Contains(BuffTag.Slow, BuffTags.Of(0xe6845bf5));                       // Deep Mud: Movement_Mod lowered, no name rule
        Assert.Contains(BuffTag.Shroud, BuffTags.Of(0x51098401));                     // Shroud Fatigue: FogResistance_MaxSubstract
        Assert.Equal([BuffTag.Stun], BuffTags.Of(0xa031530b));                        // Stunned
        Assert.Empty(BuffTags.Of(0xc3c07632));                                       // Blood Magic Cooldown: none
        Assert.Empty(BuffTags.Of(BuffId.None));
        Assert.True(BuffTags.Tagged(BuffTag.Fire).Count >= 16);
        Assert.Equal(["poison", "fire", "frost", "slow", "bleed", "shroud", "stun", "wet"], BuffTags.Known.Take(8).Select(t => t.Name));
    }

    [Fact]
    public void A_buff_the_table_misses_takes_its_game_names_tags()
    {
        BuffTags.NameOverride = id => id == 0x12345678 ? "Poisoned" : id == 0x1234567a ? "Some New Hex" : null;
        Assert.Equal([BuffTag.Poison], BuffTags.Of(0x12345678));
        Assert.Empty(BuffTags.Of(0x12345679));       // a buff a game update added, no name known: untagged
        Assert.Empty(BuffTags.Of(0x1234567a));       // named, but no rule: untagged
        Assert.Equal(1273043, BuffTags.Kiln.DataBuild);  // the game data build the table was made from
    }

    [Fact]
    public void Mods_add_tags_until_they_dispose_them()
    {
        var arcane = new BuffTag("Arcane-Burn ");
        Assert.Equal("arcane-burn", arcane.Name);
        Assert.Equal("Arcane Burn", arcane.DisplayName);
        Assert.Equal("Poison", BuffTag.Poison.DisplayName);
        Assert.Equal("No tag", default(BuffTag).DisplayName);
        using (BuffTags.Add(0x5f425faf, arcane, null))
        {
            Assert.Equal([BuffTag.Poison, arcane], BuffTags.Of(0x5f425faf));
            Assert.Contains(arcane, BuffTags.Known);
            Assert.Contains(new BuffId(0x5f425faf), BuffTags.Tagged(arcane));
            Assert.True(new EntityBuff(0x5f425faf, "Debuff").Has(arcane));
        }
        Assert.Equal([BuffTag.Poison], BuffTags.Of(0x5f425faf));
        Assert.Throws<ArgumentException>(() => new BuffTag(""));
        Assert.Throws<ArgumentException>(() => new BuffTag("two words"));
        Assert.False(BuffTag.TryParse("-", out _));
        Assert.Equal("\"wet\"", JsonSerializer.Serialize(BuffTag.Wet));
        Assert.Equal(BuffTag.Frost, JsonSerializer.Deserialize<BuffTag>("\"Frost\""));
    }

    [Fact]
    public async Task RemoveBuffsTagged_takes_off_the_debuffs_of_that_kind_only()
    {
        var buffs = new[]
        {
            new EntityBuff(0x5f425faf, "Debuff"),   // Poisoned
            new EntityBuff(0x5ac4f364, "Debuff"),   // Hemotoxin
            new EntityBuff(0x25e2886a, "Debuff"),   // Burning
            new EntityBuff(0x5f425faf, "Debuff"),   // the same id twice: once
        };
        var removed = new List<uint>();
        Task<BuffRemoveResult> Remove(EntityId t, uint id)
        {
            removed.Add(id);
            return Task.FromResult(new BuffRemoveResult(t, id, true, null));
        }
        var r = await Abilities.RemoveAll(Player, buffs, BuffSlots.Debuff | BuffSlots.TerrainDebuff, Remove, b => b.Has(BuffTag.Poison));
        Assert.Equal([0x5f425fafu, 0x5ac4f364u], removed);
        Assert.Equal(2, r.Count);
    }

    // ---- the hit-dealt trigger ---------------------------------------------------------------------------------------

    private sealed class Natives : IHitTriggerNatives
    {
        public readonly Dictionary<uint, List<(uint Id, uint Entity, TimeSpan? Remaining)>> Held = new();
        public readonly List<(EntityId, uint)> Removed = new();
        public readonly List<string> Logs = new();
        public IReadOnlyList<(uint Id, TimeSpan? Remaining)> Buffs(EntityId holder) => Held.TryGetValue(holder.Value, out var l) ? l.Select(x => (x.Id, x.Remaining)).ToList() : [];
        public uint EntityOf(EntityId holder, uint buff) => Held.TryGetValue(holder.Value, out var l) ? l.FirstOrDefault(x => x.Id == buff).Entity : 0;
        public void Remove(EntityId holder, uint buff) => Removed.Add((holder, buff));
        public void Log(string text) => Logs.Add(text);
    }

    private static EntityDamagedEvent Hit(EntityId attacker, EntityId target, AttackCategories attacks, int amount = 10, CombatOrigin origin = CombatOrigin.Game,
        uint impact = 0, EntityId root = default, ulong step = 0) =>
        new(new CombatNative.Event
        {
            Kind = CombatNative.Damaged, Attacker = attacker.Value, Target = target.Value, Part = root.Value, Source = attacker.Value, Amount = amount,
            AttackCategory = (byte)attacks, Origin = (byte)origin, HealthBefore = 100, HealthAfter = 100 - amount, HealthMax = 100,
            ImpactId = impact, Step = step,
        });

    [Fact]
    public void The_next_hits_of_an_application_run_the_handler_and_the_last_consumes()
    {
        var n = new Natives();
        n.Held[Player.Value] = [(0xabc, 900, TimeSpan.FromSeconds(10))];
        var set = new BuffHitTriggers(n) { Subscribes = false };
        var seen = new List<(EntityId Target, int Count, bool Last)>();
        set.Add(0xabc, h => seen.Add((h.Target, h.Count, h.Last)), new HitDealtOptions { Hits = 2, Attacks = AttackCategories.Melee, Consume = true }, null);

        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Magic));                         // not melee
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Melee | AttackCategories.Other)); // a block effect's own hit
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Melee, origin: CombatOrigin.Kiln)); // Combat.Damage
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Melee, amount: 0));               // no health lost
        set.OnDamaged(Hit(Wolf, Player, AttackCategories.Melee));                          // the wolf has no such buff
        Assert.Empty(seen);

        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Melee));
        set.OnDamaged(Hit(Player, Other, AttackCategories.Melee));
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Melee));                          // used up
        Assert.Equal([(Wolf, 1, false), (Other, 2, true)], seen);
        Assert.Equal([(Player, 0xabcu)], n.Removed);

        // applied again (a new buff entity): two more
        n.Held[Player.Value] = [(0xabc, 901, TimeSpan.FromSeconds(10))];
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Melee));
        Assert.Equal((Wolf, 1, false), seen[^1]);
    }

    // A mod that is gone (its boot ended: its registrations kept, its code no longer run) has its handler skipped, not run
    // as Kiln; and a late registration of a mod that unloaded is never listed, nor its cleanup left on the retired mod.
    [Fact]
    public void A_hit_dealt_handler_of_a_mod_that_is_gone_runs_none_of_its_code_and_a_late_one_is_never_listed()
    {
        var n = new Natives();
        n.Held[Player.Value] = [(0xabc, 900, TimeSpan.FromSeconds(10))];
        var set = new BuffHitTriggers(n) { Subscribes = false };
        var ran = 0;
        var boot = HostAccess.CreateContext(new ModInfo("hit-boot", "Hit Boot", "1", "."), 0, ".");
        set.Add(0xabc, _ => ran++, new HitDealtOptions(), boot);
        boot.EndBoot();
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Melee));
        Assert.Equal(0, ran);

        var gone = HostAccess.CreateContext(new ModInfo("hit-late", "Hit Late", "1", "."), 0, ".");
        Kiln.TestKit.LateCalls.LateCall(gone, () => set.Add(0xabc, _ => ran++, new HitDealtOptions(), ModContext.CurrentMod!), () => set.Count,
            Kiln.TestKit.LateCallShapes.OnTick | Kiln.TestKit.LateCallShapes.DeadOnWorker);  // the caller's own check is OnHitDealtWhile's
    }

    [Fact]
    public void A_refresh_starts_over_and_without_hits_every_hit_counts()
    {
        var n = new Natives();
        n.Held[Player.Value] = [(0xabc, 900, TimeSpan.FromSeconds(5))];
        var set = new BuffHitTriggers(n) { Subscribes = false };
        var counts = new List<int>();
        var every = new List<int>();
        set.Add(0xabc, h => counts.Add(h.Count), new HitDealtOptions { Hits = 1 }, null);
        using var all = set.Add(0xabc, h => every.Add(h.Count), new HitDealtOptions(), null);
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Ranged));
        n.Held[Player.Value] = [(0xabc, 900, TimeSpan.FromSeconds(4))];     // time runs down: the same application
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Ranged));
        n.Held[Player.Value] = [(0xabc, 900, TimeSpan.FromSeconds(9))];     // refreshed: a new application
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Ranged));
        Assert.Equal([1, 1], counts);
        Assert.Equal([1, 2, 1], every);                                    // Count is per application: the refresh is a new one
        Assert.Empty(n.Removed);
        all.Dispose();
        Assert.Equal(1, set.Count);
    }

    [Fact]
    public void One_hit_counts_once_a_weak_spots_levels_are_one_hit_on_the_creature_and_an_area_counts_each_creature()
    {
        var n = new Natives();
        n.Held[Player.Value] = [(0xabc, 900, TimeSpan.FromSeconds(10))];
        var set = new BuffHitTriggers(n) { Subscribes = false };
        var seen = new List<(EntityId Target, EntityId Level, int Count)>();
        set.Add(0xabc, h => seen.Add((h.Target, h.Hit.Target, h.Count)), new HitDealtOptions { Hits = 5 }, null);
        var weakSpot = new EntityId(5002);

        // one swing on the wolf's weak spot (health of its own): the weak spot's level, then the wolf's, one impact
        set.OnDamaged(Hit(Player, weakSpot, AttackCategories.Melee, impact: 0x111, root: Wolf, step: 40));
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Melee, impact: 0x111, root: Wolf, step: 40));
        Assert.Equal([(Wolf, weakSpot, 1)], seen);                        // once, and on the creature
        Assert.Equal(new EntityId(5000), Hit(Player, Wolf, AttackCategories.Melee).RootTarget);  // no root sent: the target
        // the weak spot's own event says so; the creature's and a hit on the creature itself don't
        Assert.True(Hit(Player, weakSpot, AttackCategories.Melee, impact: 0x111, root: Wolf).IsWeakSpot);
        Assert.False(Hit(Player, Wolf, AttackCategories.Melee, impact: 0x111, root: Wolf).IsWeakSpot);
        Assert.False(Hit(Player, Wolf, AttackCategories.Melee).IsWeakSpot);

        // one blast on two creatures: a hit on each
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Magic | AttackCategories.Area, impact: 0x222, root: Wolf, step: 41));
        set.OnDamaged(Hit(Player, Other, AttackCategories.Magic | AttackCategories.Area, impact: 0x222, root: Other, step: 41));
        // a zone's next tick (the same impact, a later step) is a new hit
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Magic | AttackCategories.Area, impact: 0x222, root: Wolf, step: 42));
        Assert.Equal([1, 2, 3, 4], seen.Select(x => x.Count));
        Assert.Equal([Wolf, Wolf, Other, Wolf], seen.Select(x => x.Target));
    }

    [Fact]
    public void CountKilnHits_counts_Combat_Damage_and_block_effect_hits_too()
    {
        var n = new Natives();
        n.Held[Player.Value] = [(0xabc, 900, null)];
        var set = new BuffHitTriggers(n) { Subscribes = false };
        var game = 0;
        var all = 0;
        set.Add(0xabc, _ => game++, new HitDealtOptions(), null);
        set.Add(0xabc, _ => all++, new HitDealtOptions { CountKilnHits = true }, null);
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.None, origin: CombatOrigin.Kiln));               // Combat.Damage
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Magic | AttackCategories.Other));                // a block effect's hit
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Melee));                                          // the game's
        set.OnDamaged(Hit(Player, Player, AttackCategories.Melee, origin: CombatOrigin.Kiln));             // itself: never
        Assert.Equal(1, game);
        Assert.Equal(3, all);
    }

    [Fact]
    public void A_handler_that_throws_is_logged_and_the_consume_still_happens()
    {
        var n = new Natives();
        n.Held[Player.Value] = [(0xabc, 900, null)];
        var set = new BuffHitTriggers(n) { Subscribes = false };
        set.Add(0xabc, _ => throw new InvalidOperationException("boom"), new HitDealtOptions { Consume = true }, null);
        set.OnDamaged(Hit(Player, Wolf, AttackCategories.Magic));
        Assert.Contains(n.Logs, l => l.Contains("boom"));
        Assert.Equal([(Player, 0xabcu)], n.Removed);
    }

    // ---- healing received ----------------------------------------------------------------------------------------------

    private static EntityHealEvent Heal(EntityId target, int amount, HealCause cause) =>
        new(new CombatNative.Event { Kind = CombatNative.Heal, Target = target.Value, Amount = amount, HealthBefore = 10, HealthMax = 500, Cause = (byte)cause });

    [Fact]
    public void Healing_received_shares_add_up_and_scale_heals_but_not_regeneration()
    {
        using var a = HealingReceivedRuntime.Add(Player, 0.5, null);
        using var b = HealingReceivedRuntime.Add(Player, -0.25, null);
        BuffHealing.BuffsOverride = e => e == Player ? [0xabcu] : [];
        using var c = BuffHealing.Add(0xabc, 0.5, null);
        using var d = BuffHealing.Add(0xdef, 9, null);            // a buff the player does not have
        Assert.Equal(1.75, HealingReceivedRuntime.Multiplier(Player), 6);
        Assert.Equal(1, HealingReceivedRuntime.Multiplier(Wolf));

        var hit = Heal(Player, 20, HealCause.Hit);
        HealingReceivedRuntime.Apply(hit);
        Assert.Equal(35, hit.Amount);
        var potion = Heal(Player, 3, HealCause.Attribute);
        HealingReceivedRuntime.Apply(potion);
        Assert.Equal(5, potion.Amount);                           // 5.25 rounds to 5
        var regen = Heal(Player, 20, HealCause.Regeneration);
        HealingReceivedRuntime.Apply(regen);
        Assert.Equal(20, regen.Amount);

        using var none = HealingReceivedRuntime.Add(Wolf, -3, null);
        var wolf = Heal(Wolf, 20, HealCause.Kiln);
        HealingReceivedRuntime.Apply(wolf);
        Assert.Equal(0, wolf.Amount);                             // never below 0
        Assert.Equal(0, HealingReceivedRuntime.Multiplier(Wolf));
        Assert.Equal(20, wolf.OriginalAmount);
    }

    [Fact]
    public void Healing_received_adds_Kilns_attribute_and_stays_a_number_for_huge_shares()
    {
        HealingReceivedRuntime.AttributeOverride = e => e == Player ? 0.25 : 0;   // what statuses, perks, talents granted
        using var a = HealingReceivedRuntime.Add(Player, 0.5, null);
        Assert.Equal(1.75, HealingReceivedRuntime.Multiplier(Player), 6);

        using var huge = HealingReceivedRuntime.Add(Other, double.MaxValue, null);
        using var huge2 = HealingReceivedRuntime.Add(Other, double.MaxValue, null);
        Assert.Equal(double.PositiveInfinity, HealingReceivedRuntime.Multiplier(Other));
        var big = Heal(Other, 20, HealCause.Hit);
        HealingReceivedRuntime.Apply(big);
        Assert.Equal(HealingReceivedRuntime.MaxHeal, big.Amount);                   // capped: health + heal stays a 32-bit number
        Assert.Equal(int.MaxValue, HealingReceivedRuntime.Scale(int.MaxValue, 2)); // a heal already larger keeps its amount
        Assert.Equal(0, HealingReceivedRuntime.Scale(0, double.PositiveInfinity)); // 0 x infinity is no number: 0 stays 0

        // the code shares overflow to +inf, a buff's shares to -inf: their sum is no number, so heals stay as they are
        BuffHealing.BuffsOverride = e => e == Other ? [0x5eau] : [];
        using var minus = BuffHealing.Add(0x5ea, -double.MaxValue, null);
        using var minus2 = BuffHealing.Add(0x5ea, -double.MaxValue, null);
        Assert.Equal(1, HealingReceivedRuntime.Multiplier(Other));
        Assert.Equal(20, HealingReceivedRuntime.Scale(20, double.NaN));
    }

    private sealed class OrderEvent : KilnEvent;

    [Fact]
    public void Kilns_before_mods_handler_runs_ahead_of_a_mods_Highest_handler_that_subscribed_first()
    {
        var order = new List<string>();
        using var mod = Events.On<OrderEvent>(_ => order.Add("mod highest"), EventPriority.Highest);
        using var normal = Events.On<OrderEvent>(_ => order.Add("mod normal"));
        using var kiln = Events.OnBeforeMods<OrderEvent>(_ => order.Add("kiln"));
        Events.Post(new OrderEvent());
        Assert.Equal(["kiln", "mod highest", "mod normal"], order);
    }

    // ---- the attack kinds of a hit ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData((byte)1, AttackCategories.Melee)]
    [InlineData((byte)2, AttackCategories.Ranged)]
    [InlineData((byte)0x24, AttackCategories.Magic | AttackCategories.Area)]
    [InlineData((byte)0, AttackCategories.None)]
    public void A_damaged_event_carries_the_hits_attack_kinds(byte raw, AttackCategories attacks)
    {
        var e = new EntityDamagedEvent(new CombatNative.Event { Kind = CombatNative.Damaged, Target = 5000, Attacker = 7, Amount = 3, AttackCategory = raw });
        Assert.Equal(raw, e.AttackCategory);
        Assert.Equal(attacks, e.Attacks);
        var hurt = new EntityHurtEvent(new CombatNative.Event { Kind = CombatNative.Hurt, Target = 5000, Attacker = 7, Amount = 3, AttackCategory = raw }, default);
        Assert.Equal(attacks, hurt.Attacks);
        Assert.False(string.IsNullOrEmpty(attacks.DisplayName()));
    }

    [Fact]
    public void Attack_kinds_have_names_for_players()
    {
        Assert.Equal("Melee", AttackCategories.Melee.DisplayName());
        Assert.Equal("Magic, Area", (AttackCategories.Magic | AttackCategories.Area).DisplayName());
        Assert.Equal("None", AttackCategories.None.DisplayName());
        Assert.Equal("Melee, 0x80", ((AttackCategories)0x81).DisplayName());
    }

    // ---- blocks ---------------------------------------------------------------------------------------------------------

    private static ModBlocks NewMod(string id) => new(id, 1) { ManifestClients = "mod" };

    private static string Listing(ModBlocks mod) => string.Join("\n", mod.Programs.Values.Select(p => p.Listing));

    [Fact]
    public void A_status_with_onHitDealt_tags_and_healing_received_registers_them_when_committed()
    {
        var healingReceived = Stat.HealingReceived;
        Assert.True(HealingReceivedRuntime.Defined);                  // naming it defines Kiln's attribute
        Assert.Equal(Attributes.HealingReceived.Guid, healingReceived.Attribute);
        Assert.Equal("kiln:healing-received", Attributes.HealingReceived.Key);
        Assert.Equal("Healing Received", healingReceived.DisplayName);
        var mod = NewMod("lanef-status");
        var status = new StatusBlock
        {
            Name = "Empower", Kind = StatusKind.Buff, Seconds = 20,
            Tags = [BuffTag.Fire, "arcane"],
            Modifies = new Dictionary<Stat, double> { [Stat.HealingReceived] = 0.5, [Stat.MoveSpeed] = 0.1 },
            OnHitDealt = new HitsDealtBlock { Hits = 3, Attacks = AttackCategories.Melee, Consume = true, Effects = [new EffectBlock { Damage = Damage.Fire(10) }] },
        };
        var (handle, low, _) = Compiler.Lower(mod, "empower", status);
        var listing = Listing(mod);
        // healing-received is Kiln's mod attribute: the game applies it as it applies move speed
        Assert.Equal(2, listing.Split('\n').Count(l => l.Contains("applyAttributeValue(")));
        Assert.Contains(mod.Programs.Keys, k => k.ToString() != "" && mod.Programs[k].Listing.Contains("applyDamage("));
        var buff = BuffId.Of(handle.Guid);
        var before = Abilities.HitTriggers.Count;
        low.CommitAfter();
        try
        {
            Assert.Equal(3, StatusHooks.CountOf("lanef-status"));    // two tags and the trigger
            Assert.Equal([BuffTag.Fire, new BuffTag("arcane")], BuffTags.Of(buff));
            Assert.Equal(before + 1, Abilities.HitTriggers.Count);
        }
        finally
        {
            StatusHooks.Forget("lanef-status");
        }
        Assert.Empty(BuffTags.Of(buff));
        Assert.Equal(before, Abilities.HitTriggers.Count);
    }

    [Fact]
    public void Cleanses_signals_the_server_and_a_perk_grants_healing_received_like_any_stat()
    {
        var mod = NewMod("lanef-cleanse");
        Compiler.Lower(mod, "antidote", new StatusBlock { Name = "Antidote", Kind = StatusKind.Buff, Seconds = 1, OnApply = [new EffectBlock { Cleanses = [BuffTag.Poison, BuffTag.Bleed] }] });
        var signals = Listing(mod).Split('\n').Where(l => l.Contains("kiln.Signal(target,")).ToList();
        Assert.Equal(2, signals.Count);
        Assert.All([AbilityRuntime.CleanseTag(BuffTag.Poison), AbilityRuntime.CleanseTag(BuffTag.Bleed)],
            t => Assert.Equal(0xB1120000u, t & 0xFFFF8000u));                  // Kiln's cleanse tags: their own signal range
        var perkMod = NewMod("lanef-perk");
        var perk = new PerkBlock { Name = "Blessed", Modifies = new Dictionary<Stat, double> { [Stat.HealingReceived] = 0.2 } };
        Compiler.Lower(perkMod, "blessed", perk);                             // no refusal: the game grants the mod attribute
        Assert.Contains(perkMod.Programs.Values, p => p.Listing.Contains("applyAttributeValue("));
    }

    [Fact]
    public void The_json_shapes_read()
    {
        var s = BlockJson.Parse<StatusBlock>("""
            { "name": "Empower", "seconds": 20, "tags": ["fire", "arcane"], "modifies": { "healing-received": 0.25 },
              "onHitDealt": { "hits": 3, "attacks": "melee, magic", "consume": true, "effects": [ { "cleanses": ["poison"] } ] } }
            """);
        Assert.Equal([BuffTag.Fire, new BuffTag("arcane")], s.Tags);
        Assert.Equal(0.25, s.Modifies[Stat.HealingReceived]);
        Assert.Equal(AttackCategories.Melee | AttackCategories.Magic, s.OnHitDealt!.Attacks);
        Assert.Equal(3, s.OnHitDealt.Hits);
        Assert.True(s.OnHitDealt.Consume);
        Assert.False(s.OnHitDealt.CountKilnHits);
        Assert.True(BlockJson.Parse<StatusBlock>("""{ "name": "E", "seconds": 1, "onHitDealt": { "countKilnHits": true, "effects": [ { "cleanses": ["poison"] } ] } }""").OnHitDealt!.CountKilnHits);
        Assert.Equal(Stat.HealingReceived.Attribute, BlockJson.Parse<StatusBlock>("""{ "name": "E", "seconds": 1, "modifies": { "kiln:healing-received": 0.1 } }""").Modifies.Keys.Single().Attribute);
        Assert.Throws<JsonException>(() => BlockJson.Parse<EffectBlock>("""{ "cleanses": ["two words"] }"""));
    }

    [Fact]
    public void A_block_files_buffTags_tag_buffs_until_the_mod_makes_its_blocks_again()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lanef-bufftags-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "blocks"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "blocks", "tags.json"), """{ "buffTags": { "0x741a5d15": ["poison"], "nothing": ["x"], "game:buff_5f425faf": ["two words"] } }""");
            var mod = NewMod("lanef-json");
            BlockJson.LoadMod(mod, dir);
            Assert.Equal([BuffTag.Bleed, BuffTag.Poison], BuffTags.Of(0x741a5d15));
            Assert.Contains(mod.Errors, x => x.Contains("\"nothing\" names no buff"));
            Assert.Contains(mod.Errors, x => x.Contains("is no buff tag"));
            mod.Reset();
            Assert.Equal([BuffTag.Bleed], BuffTags.Of(0x741a5d15));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
