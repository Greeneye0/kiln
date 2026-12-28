// SPDX-License-Identifier: MIT
// What a container can be upgraded to (1.0), the managed side with no game: the block's two offers as recipes, what is refused
// or not offered, and what follows an upgrade: the old container's settings on the new one, crafting stock kept through a
// restart, and what a player reads whose upgrade was refused. The request and the payment: native container_upgrade_test.cpp.
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

public sealed partial class ContainerRulesTests
{
    private static readonly Guid Big = Guid.Parse("11111111-0000-4000-8000-000000000003");
    private const uint BigItem = 88;

    private sealed class Workshop : IContainerUpgrades
    {
        public readonly Dictionary<Guid, (UpgradeOffer? Bigger, UpgradeOffer? Stock)> Offers = [];
        public readonly List<UpgradeRow> Rows = [];
        public string? Why;
        public int SetOffers(Guid template, UpgradeOffer? bigger, UpgradeOffer? stock) { Offers[template] = (bigger, stock); return 0; }
        public int DropOffers(Guid template) => Offers.Remove(template) ? 0 : 1;
        public UpgradeRow[] TakeUpgrades()
        {
            var rows = Rows.ToArray();
            Rows.Clear();
            return rows;
        }
        public string? UpgradesOff() => Why;
    }

    private static ContainerUpgrade Costs(int wood, string? to = null) => new() { To = to is null ? default(ItemRef?) : new ItemRef(to), Needs = new Dictionary<ItemRef, int> { ["Wood"] = wood } };

    private static ModBlocks UpgradeMod() => new("m", 1) { ManifestClients = "mod" };

    private static (JsonObject Json, Lowered Low) Define(ModBlocks mod, string name, ContainerBlock block)
    {
        var (handle, low, _) = Compiler.Lower(mod, name, block);
        mod.Handles[name] = handle;
        return (low.Json, low);
    }

    /// <summary>The mod's start up to the moment the game's content is ready.</summary>
    private static void Ready(ModBlocks mod, Lowered low)
    {
        low.RunAfterCommitForTests();
        var checks = mod.ReadyChecks.ToList();
        mod.ReadyChecks.Clear();
        foreach (var check in checks) check(text => Assert.Fail(text));
    }

    private static Guid Placed(string name) => BlockIds.Derive("m", "template", $"{name}.prop");

    [Fact]
    public void The_two_upgrades_become_recipes_no_menu_lists()
    {
        var mod = UpgradeMod();
        var big = Define(mod, "big", new ContainerBlock { Name = "Big", Slots = 48 });
        var small = JsonSerializer.Deserialize<ContainerBlock>("""
            { "name": "Small", "slots": 16, "upgrade": { "to": "big", "needs": { "Wood": 20, "Iron_Bar": 3 } }, "stockUpgrade": { "needs": { "Wood": 5 } } }
            """, BlockJson.SharedOptions)!;
        var inCode = new ContainerBlock
        {
            Name = "Small", Slots = 16, StockUpgrade = Costs(5),
            Upgrade = new() { To = mod.Handles["big"], Needs = new Dictionary<ItemRef, int> { ["Wood"] = 20, ["Iron_Bar"] = 3 } },
        };
        var (json, low) = Define(mod, "small", small);
        var recipes = json["recipes"]!.AsArray();
        Assert.Equal(2, recipes.Count);
        Assert.All(recipes, r => Assert.Equal(Compiler.UpgradeWorkshop, (string?)r!["station"]));
        Assert.All(recipes, r => Assert.Null(r!["menu"]));
        Assert.Equal(mod.Handles["big"].GameName, (string?)recipes[0]!["outputs"]![0]!["item"]);
        Assert.Equal(mod.Handles["small"].GameName, (string?)recipes[1]!["outputs"]![0]!["item"]);
        Assert.Equal(20, (int)recipes[0]!["inputs"]![0]!["count"]!);
        Assert.Equal("m:big", (string?)json["furniture"]!["upgrade"]!["to"]);
        Assert.Equal(5, (int)json["furniture"]!["stockUpgrade"]!["needs"]!["Wood"]!);
        // code with a handle and a data file with a name are the same
        Assert.True(JsonNode.DeepEquals(json, Define(mod, "small", inCode).Json));
        Assert.Equal(small.StockUpgrade, inCode.StockUpgrade);
        // nothing before the game's content is ready; then both containers are known, the big one as having none
        Assert.Empty(_upgrades.Offers);
        Ready(mod, low);
        Ready(mod, big.Low);
        var (bigger, stock) = _upgrades.Offers[Placed("small")];
        Assert.Equal((Placed("big"), mod.Handles["big"].Id), (bigger!.Template, bigger.Item));
        Assert.Equal((string?)recipes[0]!["guid"], bigger.Recipe.ToString());
        Assert.Equal(Placed("small"), stock!.Template);
        Assert.NotEqual(bigger.RecipeId, stock.RecipeId);
        Assert.Equal((null, null), _upgrades.Offers[Placed("big")]);
        Assert.Empty(mod.Warnings);
        ContainerUpgrades.Forget("m");
        Assert.Empty(_upgrades.Offers);
    }

    [Fact]
    public void An_upgrade_that_cannot_be_is_an_error_with_its_field()
    {
        var mod = UpgradeMod();
        Define(mod, "big", new ContainerBlock { Name = "Big", Slots = 48 });
        string Field(ContainerBlock b) => Assert.Throws<BlockError>(() => Compiler.Lower(mod, "small", b)).Message;
        Assert.Contains("upgrade.to", Field(new() { Name = "S", Upgrade = Costs(1) }));
        Assert.Contains("upgrade.to", Field(new() { Name = "S", Upgrade = Costs(1, "Wood") }));  // an item of the game
        Assert.Contains("upgrade.needs", Field(new() { Name = "S", Upgrade = new() { To = "big" } }));
        Assert.Contains("upgrade.needs[Wood]", Field(new() { Name = "S", Upgrade = Costs(0, "big") }));
        Assert.Contains("stockUpgrade.to", Field(new() { Name = "S", StockUpgrade = Costs(1, "big") }));
        Assert.Contains("stockUpgrade", Field(new() { Name = "S", CraftingStock = true, StockUpgrade = Costs(1) }));
        mod.Handles["small"] = Compiler.Lower(mod, "small", new ContainerBlock { Name = "S" }).Handle;
        Assert.Contains("itself", Field(new() { Name = "S", Upgrade = Costs(1, "small") }));
    }

    [Theory]
    [InlineData(24, 16, "16 slots")]
    [InlineData(null, 48, "could not be read")]
    public void An_upgrade_that_would_not_keep_the_items_is_not_offered_and_says_so(int? now, int then, string says)
    {
        var mod = UpgradeMod();
        Define(mod, "big", new ContainerBlock { Name = "Big", Slots = then });
        var (_, low) = Define(mod, "small", new ContainerBlock { Name = "Small", Slots = now, Upgrade = Costs(1, "big"), StockUpgrade = Costs(2) });
        Ready(mod, low);
        var (bigger, stock) = _upgrades.Offers[Placed("small")];
        Assert.Null(bigger);
        Assert.NotNull(stock);  // that one keeps the container
        Assert.Contains(says, Assert.Single(mod.Warnings));
    }

    [Fact]
    public void An_eight_slot_chest_can_grow_because_the_game_copies_its_first_page()
    {
        var mod = UpgradeMod();
        Define(mod, "big", new ContainerBlock { Name = "Big", Slots = 32 });
        var (_, low) = Define(mod, "small", new ContainerBlock { Name = "Small", Slots = 8, Upgrade = Costs(1, "big") });
        Ready(mod, low);
        Assert.NotNull(_upgrades.Offers[Placed("small")].Bigger);
    }

    [Fact]
    public void Slots_are_compared_in_the_whole_rows_the_game_gives()
    {
        // 27 and 25 are both 32 in the game: every item keeps its slot
        var mod = UpgradeMod();
        Define(mod, "big", new ContainerBlock { Name = "Big", Slots = 25 });
        var (_, low) = Define(mod, "small", new ContainerBlock { Name = "Small", Slots = 27, Upgrade = Costs(1, "big") });
        Ready(mod, low);
        Assert.NotNull(_upgrades.Offers[Placed("small")].Bigger);
    }

    [Fact]
    public void The_stop_of_the_games_upgrade_lets_a_containers_own_through()
    {
        var mod = UpgradeMod();
        var big = Define(mod, "big", new ContainerBlock { Name = "Big", Slots = 48 });
        var small = Define(mod, "small", new ContainerBlock { Name = "Small", Slots = 16, Upgrade = Costs(1, "big") });
        var stock = Define(mod, "stock", new ContainerBlock { Name = "Stock", Slots = 16, StockUpgrade = Costs(1) });
        static bool Stopped(string name)
        {
            var e = new ContainerActionEvent { Action = ContainerActionKind.Upgrade, Container = new EntityId(1) };
            ContainerRuntime.CheckUpgrade(e, _ => Placed(name));
            return e.Canceled;
        }
        try
        {
            Ready(mod, big.Low);
            Ready(mod, small.Low);
            Ready(mod, stock.Low);
            Assert.True(Stopped("big"));     // it has none of its own: only the game's could be asked for
            Assert.False(Stopped("small"));  // kiln-items checks which one it is
            Assert.False(Stopped("stock"));
            ContainerUpgrades.Forget("m");
            Assert.True(Stopped("small"));
        }
        finally { ContainerRuntime.Forget("m"); }
    }

    [Fact]
    public void Slots_and_stock_come_from_the_template_when_the_block_does_not_say()
    {
        Compiler.TemplateSays = t => t == Placed("small") ? (16, true) : (32, false);
        var mod = UpgradeMod();
        Define(mod, "big", new ContainerBlock { Name = "Big" });
        var (_, low) = Define(mod, "small", new ContainerBlock { Name = "Small", Upgrade = Costs(1, "big"), StockUpgrade = Costs(2) });
        Ready(mod, low);
        Assert.NotNull(_upgrades.Offers[Placed("small")].Bigger);
        Assert.Null(_upgrades.Offers[Placed("small")].Stock);
        Assert.Contains("crafting stock already", Assert.Single(mod.Warnings));
    }

    [Fact]
    public void An_author_s_own_upgrade_on_the_template_stays_the_game_s()
    {
        var mod = UpgradeMod();
        var small = JsonSerializer.Deserialize<ContainerBlock>("""{ "name": "Small", "tweakPlaced": { "UpgradeStorage.increaseSizeConfig.recipe": "00000000-0000-0000-0000-000000000000" } }""", BlockJson.SharedOptions)!;
        Ready(mod, Define(mod, "small", small).Low);
        Assert.Empty(_upgrades.Offers);
    }

    [Fact]
    public void The_stock_channel_ignores_offers_and_lists_from_players()
    {
        var channel = new NetChannel("kiln:test-container", "1", false, null, 65536);
        var client = new NetPeer(7);
        var server = new NetPeer(NetNative.PeerServer);
        var hidden = new NetContext(channel, server, NetDirection.ToClient) { HiddenSender = Player };
        var calls = 0;
        try
        {
            BaseStockNet.RegisterContainers(channel);
            BaseStockNet.HostingHook = () => false;
            BaseStockNet.ServerSideHook = () => true;
            BaseStockNet.ApplyPlacedHook = (_, _) => ++calls;
            foreach (var ctx in new[] { new NetContext(channel, client, NetDirection.ToServer), new NetContext(channel, client, NetDirection.ToClient), hidden })
            {
                channel.ById[17].Handler!(new PlacedStockLists([7], []), ctx);
                channel.ById[18].Handler!(new UpgradeOfferList([new(Box, default, default, Big)]), ctx);
            }
            Assert.Equal(0, calls);
            Assert.Empty(_upgrades.Offers);
        }
        finally { BaseStockNet.ResetForTests(); }
    }

    private void Offer()
    {
        var up = new UpgradeOffer(Guid.NewGuid(), Big, BigItem, Costs(20, "big"));
        Assert.Null(ContainerUpgrades.SetKind("m", Box, "small", up, new(Guid.NewGuid(), Box, 0, Costs(5))));
    }

    [Fact]
    public void Another_container_takes_over_what_was_set_on_the_old_one()
    {
        Offer();
        Assert.True(Set(A, "a:iron").Kept);
        ContainerRules.SetDeposit(A, true, "m", keep: true);
        Run();
        Assert.Equal((20, 5), (ContainerRules.Of(A)!.Upgrade!.Needs["Wood"], ContainerRules.Of(A)!.StockUpgrade!.Needs["Wood"]));
        // the game's step: the old one goes, the new one stands there a step later
        var at = _game.Chests[A.Value].At;
        _upgrades.Rows.Add(new(A, Player, UpgradeWhat.Bigger, UpgradeWhy.None, at, Big));
        _game.Chests.Remove(A.Value);
        _store.Records.Remove(A.Value);
        Run(1);
        Assert.Equal((Big, at), Assert.Single(_game.Coming));
        _game.Chests[Table.Value] = (Big, BigItem, at);
        Run();
        var now = ContainerRules.Of(Table)!;
        Assert.Equal((ItemSelector)"a:iron", now.Accepts);
        Assert.True(now.AreaDeposit);
        Assert.Null(now.Upgrade);
        Assert.Equal([Iron], _native.Placed[Table.Value]);
        Assert.False(_native.Placed.ContainsKey(A.Value));
        var e = Assert.IsType<ContainerUpgradedEvent>(Assert.Single(_game.Posted));
        Assert.Equal((Table, A, Player, false), (e.Container, e.Before, e.Player, e.CraftingStock));
        Restart();
        ContainerRules.Load(Table, _store.Records[Table.Value]);
        Run();
        Assert.Equal((ItemSelector)"a:iron", ContainerRules.Of(Table)!.Accepts);
    }

    [Fact]
    public void A_joined_game_has_its_server_s_offers_until_it_leaves()
    {
        Offer();  // this game has the mod too, in a version of its own
        var ours = _upgrades.Offers[Box];
        var sent = ContainerUpgrades.Offered();
        Assert.Equal(new UpgradeOfferRow(Box, ours.Bigger!.Recipe, Big, ours.Stock!.Recipe), Assert.Single(sent.Rows));
        Guid recipe = Guid.NewGuid(), other = Guid.NewGuid();
        ContainerUpgrades.SetRemote(new([new(Box, recipe, Big, default), new(other, default, default, recipe)]));
        Assert.Equal((recipe, (UpgradeOffer?)null), (_upgrades.Offers[Box].Bigger!.Recipe, _upgrades.Offers[Box].Stock));
        Assert.Equal((recipe, other), (_upgrades.Offers[other].Stock!.Recipe, _upgrades.Offers[other].Stock!.Template));
        Offer();  // its own mod says it again
        Assert.Equal(recipe, _upgrades.Offers[Box].Bigger!.Recipe);
        ContainerUpgrades.SetRemote(UpgradeOfferList.None);
        Assert.False(_upgrades.Offers.ContainsKey(other));
        Assert.NotNull(_upgrades.Offers[Box].Stock);
        ContainerUpgrades.Forget("m");
        Assert.True(ContainerUpgrades.Offered().Empty);
    }

    [Fact]
    public void A_late_replacement_has_no_block_defaults_from_the_old_one_and_keeps_new_settings()
    {
        Offer();
        Set(A, "a:iron");
        ContainerRules.SetStock(A, true, "m", keep: false);
        ContainerRules.SetDeposit(A, false, "m", keep: true);
        Run();
        var at = _game.Chests[A.Value].At;
        _upgrades.Rows.Add(new(A, Player, UpgradeWhat.Bigger, UpgradeWhy.None, at, Big));
        _game.Chests.Remove(A.Value);
        Run(1);
        Assert.False(_native.Placed.ContainsKey(A.Value));
        Assert.False(_stock.Set.ContainsKey(A.Value));
        _game.Chests[A.Value] = _game.Chests[B.Value];
        _game.Lives[A.Value] = 2;
        Set(A, "a:wood");
        _game.Chests[Table.Value] = (Big, BigItem, at);
        ContainerRules.SetDeposit(Table, true, "m", keep: true);
        Run();
        Assert.Equal((ItemSelector)"a:wood", ContainerRules.Of(A)!.Accepts);
        Assert.Equal((ItemSelector)"a:iron", ContainerRules.Of(Table)!.Accepts);
        Assert.True(ContainerRules.Of(Table)!.AreaDeposit);
        Assert.Null(ContainerRules.Of(Table)!.CraftingStock);
    }

    [Fact]
    public void A_paid_stock_notice_cannot_grant_stock_to_another_chest()
    {
        Offer();
        _stock.Set[A.Value] = (true, null);
        _upgrades.Rows.Add(new(A, Player, UpgradeWhat.Stock, UpgradeWhy.None, _game.Chests[A.Value].At, Box));
        _game.Chests[A.Value] = _game.Chests[B.Value];
        Run();
        Assert.Empty(_game.Posted);
        Assert.Empty(_stock.Set);
        Assert.Empty(_store.Records);
    }

    [Fact]
    public void An_upgrade_cancels_the_first_fill_rolled_during_the_same_tick()
    {
        var at = _game.Chests[A.Value].At;
        var spot = ContainerRuntime.Spot(Big, at);
        var book = ContainerRuntime.TestBook = new FilledContainers();
        try
        {
            book.Pending[spot] = new FilledContainers.FillProgress { Stacks = [new("scraps", 2)] };
            ContainerRuntime.MarkFilled(Big, at);
            Assert.Empty(book.Pending);
            Assert.True(book.Filled.ContainsKey(spot));
        }
        finally { ContainerRuntime.TestBook = null; }
    }

    [Fact]
    public void An_upgrade_the_game_took_back_changes_nothing()
    {
        Offer();
        Set(A, "a:iron");
        _upgrades.Rows.Add(new(A, Player, UpgradeWhat.Bigger, UpgradeWhy.None, _game.Chests[A.Value].At, Big));
        Run(700);
        Assert.Empty(_game.Posted);
        Assert.Empty(_game.Coming);
        Assert.Equal((ItemSelector)"a:iron", ContainerRules.Of(A)!.Accepts);
        Assert.Equal([Iron], _native.Placed[A.Value]);
    }

    [Fact]
    public void A_save_before_the_next_tick_keeps_a_paid_upgrade_and_defers_the_event()
    {
        ContainerRules.Boot();
        Offer();
        _upgrades.Rows.Add(new(A, Player, UpgradeWhat.Stock, UpgradeWhy.None, _game.Chests[A.Value].At, Box));
        ServiceEntityData.RaiseStaging();
        ServiceEntityData.RaiseStaging();
        Assert.Contains("stock", _store.Records[A.Value]);
        Assert.Empty(_game.Posted);
        Run(2);
        Assert.Single(_game.Posted);
    }

    [Fact]
    public void Paid_crafting_stock_is_one_container_s_and_there_after_a_restart()
    {
        Offer();
        _game.InBases.UnionWith([A.Value, B.Value]);
        _upgrades.Rows.Add(new(A, Player, UpgradeWhat.Stock, UpgradeWhy.None, _game.Chests[A.Value].At, Box));
        Run();
        Assert.Equal((true, (bool?)null), _stock.Set[A.Value]);
        Assert.False(_stock.Set.ContainsKey(B.Value));
        Assert.True(ContainerRules.Of(A)!.CraftingStock);
        Assert.Null(ContainerRules.Of(A)!.StockUpgrade);  // it is
        Assert.NotNull(ContainerRules.Of(A)!.Upgrade);
        Assert.NotNull(ContainerRules.Of(B)!.StockUpgrade);
        var e = Assert.IsType<ContainerUpgradedEvent>(Assert.Single(_game.Posted));
        Assert.True(e.CraftingStock && e.Container == A && e.Before == A && e.Involves(Player) && !e.Involves(B));
        Restart();
        ContainerRules.Load(A, _store.Records[A.Value]);
        Run();
        Assert.Equal((true, (bool?)null), _stock.Set[A.Value]);
    }

    [Fact]
    public void Stock_paid_in_an_earlier_step_goes_to_the_bigger_container_and_survives_restart()
    {
        Offer();
        var at = _game.Chests[A.Value].At;
        _upgrades.Rows.Add(new(A, Player, UpgradeWhat.Stock, UpgradeWhy.None, at, Box, 1));
        Run(1);
        Assert.True(ContainerRules.Of(A)!.CraftingStock);
        _upgrades.Rows.Add(new(A, B, UpgradeWhat.Bigger, UpgradeWhy.None, at, Big, 1));
        _game.Chests.Remove(A.Value);
        _store.Records.Remove(A.Value);
        _game.Chests[Table.Value] = (Big, BigItem, at);
        Run(1);
        Assert.False(_stock.Set.ContainsKey(A.Value));
        Assert.True(_stock.Set[Table.Value].Stock);
        Assert.True(ContainerRules.Of(Table)!.CraftingStock);
        Restart();
        ContainerRules.Load(Table, _store.Records[Table.Value]);
        Run();
        Assert.True(_stock.Set[Table.Value].Stock);
    }

    [Fact]
    public void A_refused_player_reads_why_and_that_nothing_was_paid()
    {
        Offer();
        _upgrades.Rows.Add(new(A, Player, UpgradeWhat.Refused, UpgradeWhy.NoBase, default, default));
        _upgrades.Rows.Add(new(A, Player, UpgradeWhat.Refused, UpgradeWhy.NotOffered, default, default));
        _upgrades.Rows.Add(new(A, EntityId.None, UpgradeWhat.Refused, UpgradeWhy.OwnPage, default, default));
        _upgrades.Rows.Add(new(B, Player, UpgradeWhat.Refused, UpgradeWhy.Busy, default, default));
        Run();
        Assert.Equal([(Player, UpgradeTexts.NoBase.For("de")), (Player, UpgradeTexts.No.For("de")), (Player, UpgradeTexts.Busy.For("de"))], _game.Told);
        var refused = _game.Posted.Cast<ContainerUpgradeRefusedEvent>().ToList();
        Assert.Equal([ContainerUpgradeRefusal.NoBase, ContainerUpgradeRefusal.NotOffered, ContainerUpgradeRefusal.UnsafePages, ContainerUpgradeRefusal.Busy],
            refused.Select(e => e.Reason));
        Assert.True(refused[3].Involves(B) && refused[3].Involves(Player) && !refused[3].Involves(A));
        foreach (var text in new[] { UpgradeTexts.No, UpgradeTexts.NoBase, UpgradeTexts.Already, UpgradeTexts.Busy })
        {
            Assert.Equal(ContainerTexts.One.Languages.Order(), text.Languages.Order());
            Assert.Equal(15, text.Languages.Select(text.For).Distinct().Count());
        }
    }

    [Fact]
    public void Without_the_game_s_places_an_upgrade_is_not_offered_and_says_why()
    {
        _upgrades.Why = "not on this game version";
        var mod = UpgradeMod();
        Ready(mod, Define(mod, "plain", new ContainerBlock { Name = "Plain" }).Low);
        Assert.Empty(mod.Warnings);
        Ready(mod, Define(mod, "small", new ContainerBlock { Name = "Small", StockUpgrade = Costs(2) }).Low);
        Assert.Contains("not on this game version", Assert.Single(mod.Warnings));
        Assert.Empty(_upgrades.Offers);
    }
}
