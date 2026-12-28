// SPDX-License-Identifier: MIT
// The handle of a left-out block (LeftOut.cs) has the ids and the name the block has when it is there, for every kind that
// has such a handle: a mod that keeps an id, compares one or sends one is right with and without the block, and no id is 0.
#pragma warning disable KILNX037  // characters' own looks are experimental
using Kiln;
using Xunit;

namespace LeftOutOfAMod;

public sealed class LeftOutIdentityTests : IDisposable
{
    private const string Mod = "Left-Ids";  // an upper-case letter: some kinds' names are lower-cased
    private readonly Kiln.BlockTests.NpcFixtureScope _npc = new(pets: true);
    private readonly Func<string, (ItemId Id, bool Gear)?> _find = PetCompiler.FindItem;
    private readonly ModBlocks _mod = new(Mod, 1) { ManifestClients = "mod" };

    public LeftOutIdentityTests()
    {
        NpcServerSide.OnTickThread = () => false;
        NpcServerSide.IsClient = () => true;
        NpcServerSide.ServerRunning = () => false;
        PetCompiler.FindItem = _ => (new ItemId(0x1234), true);
    }

    public void Dispose()
    {
        PetCompiler.FindItem = _find;
        _mod.Reset();
        _npc.Dispose();
    }

    private static readonly EffectBlock Heal = new() { Heal = 1 };
    private static readonly RecipeBlock Recipe = new() { Output = "Material_T1_Metal_Sheets", Needs = { ["Material_T1_Metal_Scraps"] = 1 } };
    private static readonly WindowBlock Window = BlockJson.Parse<WindowBlock>("""{ "title": "T", "rows": [ { "type": "button", "label": "R", "does": { "toast": "x" } } ] }""");

    private static NpcMotionsBlock Motions() => new()
    {
        Bindings = [.. Enum.GetValues<NpcMotionRole>().SelectMany(r => Enumerable.Range(0, NpcBodyRig.Variants(r)).
            Select(v => new NpcMotionBinding(r, v, "pose", r == NpcMotionRole.Interaction ? NpcBodyRig.FisherInteraction : null)))],
    };

    /// <summary>One of each kind, and each kind with an old name where it takes one.</summary>
    private static readonly (string Name, Func<ModBlocks, Made> Make)[] Samples =
    [
        S("effect", Heal),
        S("status", new StatusBlock { Name = "S", Seconds = 5 }), S("status-was", new StatusBlock { Name = "S", Seconds = 5, Was = "old" }),
        S("spell", Spell()), S("spell-was", Spell() with { Was = "old" }),
        S("item", new ItemBlock { Name = "I" }), S("item-was", new ItemBlock { Name = "I", Was = "old" }),
        S("item-legacy", new ItemBlock { Name = "I", Identity = BlockIdentity.Legacy(new Guid("5c0a1c5e-7f0e-4b53-9a9e-3a1f0f6f3b11")) }),
        S("weapon", new WeaponBlock { Name = "W", Class = WeaponClass.Sword }), S("weapon-was", new WeaponBlock { Name = "W", Class = WeaponClass.Sword, Was = "old" }),
        S("wand", Wand()), S("wand-was", Wand() with { Was = "old" }),
        S("armor", Json<ArmorBlock>("""{ "name": "Ring", "slot": "ring" }""")), S("armor-was", Json<ArmorBlock>("""{ "name": "Ring", "slot": "ring", "was": "old" }""")),
        S("cosmetic", new CosmeticBlock { Name = "C", Slot = CosmeticSlot.Head, Look = new WornLook { Like = "Vanity_TX_Hunter_Helmet" } }),
        S("hair", new HairBlock { Name = "H", Look = new WornLook { Like = "VC_Hair_04_02_frenchcrop" }, Was = "old" }),
        S("beard", new BeardBlock { Name = "B", Look = new WornLook { Like = "VC_Beard12_stubble" }, Was = "old" }),
        S("body-part", new BodyPartBlock { Name = "P", Part = BodyPartSlot.Hair, Look = new WornLook { Like = "VC_Hair_04_02_frenchcrop" }, Was = "old" }),
        S("body-part-placed", new BodyPartBlock { Name = "P", Place = "other-mod:back", Look = new WornLook { Like = "VC_Hair_04_02_frenchcrop" }, Was = "old" }),
        S("body-place", new BodyPlaceBlock { Name = "Back", Was = "old" }),
        S("body-region", new BodyRegionBlock { Name = "Ears", Of = BodyPartSlot.Head, Bone = "Head", Was = "old" }),
        S("prop", new PropBlock { Name = "P", Visual = new VisualBlock { Like = "Prop_Decoration_Comfort1_T0_Table_Medium" }, Was = "old" }),
        S("container", new ContainerBlock { Name = "C", Slots = 24 }), S("door", new DoorBlock { Name = "D", Was = "old" }),
        S("bed", new BedBlock { Name = "B" }), S("seat", new SeatBlock { Name = "S" }),
        S("brush", new TerrainBrushBlock { Name = "B", Radius = 0.5 }), S("brush-was", new TerrainBrushBlock { Name = "B", Radius = 0.5, Was = "old" }),
        S("recipe", Recipe),
        S("strength", new StrengthBlock { Hardness = Hardness.Hard, Health = 300 }), S("surface", new SurfaceBlock()),
        S("perk", new PerkBlock { Name = "P", Modifies = { [Stat.Strength] = 5 }, Was = "old" }),
        S("ability", new AbilityBlock { Name = "A", Delivery = new SelfBlock { Effects = [Heal] }, Was = "old" }),
        S("trigger", new TriggerBlock { On = "sprinting", Do = [Heal], Was = "old" }),
        S("talent", new TalentBlock { Name = "T", Modifies = { [Stat.Strength] = 5 }, Was = "old" }),
        S("talent-in-game-tree", new TalentBlock { Name = "T", Modifies = { [Stat.Strength] = 5 }, Game = new GameTreePlace { From = ["0x8efcc472"], Offset = [170, 0] } }),
        S("tree", new TalentTreeBlock { Name = "T", Was = "old", Nodes = { ["one"] = new TalentBlock { Name = "One", Modifies = { [Stat.Strength] = 1 } } } }),
        S("creature-of-the-game", new CreatureBlock { Body = Bodies.Vukah, Was = "old" }),
        S("body", new BodyBlock { Template = "Enemy_Vukah_Melee" }),
        S("npc-motions", Motions()),
        S("animation", new AnimationBlock { Like = "vukah" }),
        S("ai", new AIBlock { Sight = 25, Aggro = 15, Leash = 30 }),
        S("behaviour", new BehaviourBlock()),
        S("attack", new AttackBlock { Plays = "Slam", OnHit = [Heal] }), S("attack-named", new AttackBlock { Name = "slam", Plays = "Slam", OnHit = [Heal] }),
        S("rule", new RuleBlock { Every = 1, Do = [Act.SetPhase("hurt")] }), S("rule-named", new RuleBlock { Name = "count", Every = 1, Do = [Act.SetPhase("hurt")] }),
        S("routine", new RoutineBlock { Was = "old" }),
        S("Pet", new PetBlock { Creature = "game:enemy_wildbeast_wolf", Was = "Old" }),
        S("Taming", new TamingBlock { Creatures = ["game:enemy_wildbeast_wolf_earlygame"], Steps = [TamingStepBlock.Weaken(0.4)], Was = "Old" }),
        S("vfx", new VfxBlock { Light = new LightBlock { Color = "#ff8040", Radius = 6f, Brightness = 3f }, Was = "old" }),
        S("material", new MaterialBlock { Was = "old" }), S("material-replaces", new MaterialBlock { Replaces = "39745562-5d58-4749-bc64-582e5630324a" }),
        S("screen", new ScreenEffectBlock { Was = "old" }),
        S("color", new CharacterColorBlock { Name = "E", Kind = CharacterColorKind.Skin, Color = "#B8452C", Was = "old" }),
        S("preset", new CharacterPresetBlock { Name = "T", Base = "Preset 08", Was = "old" }),
        S("window", Window), S("hud", new HudLineBlock { Text = "x" }),
        S("key", new KeyBindingBlock { Key = "F8", Was = "old", Does = new UiAction { Toast = "x" } }),
        S("rarity-roll", new RarityRollBlock { Items = ["Weapon_*"], Weights = new Dictionary<Rarity, double> { [Rarity.Common] = 1 } }),
        S("rarity-upgrade", new RarityUpgradeBlock { Items = ["Weapon_*"], Steps = { [Rarity.Uncommon] = new UpgradeStep() }, Max = Rarity.Uncommon }),
        S("furniture", new GameFurnitureBlock { Pieces = ["*Mirror*"], Sits = new SpotBlock() }),
    ];

    public sealed record Made(BlockHandle Real, BlockHandle? Out, Type Kind);

    private static T Json<T>(string text) where T : class, IBlock => BlockJson.Parse<T>(text);
    private static SpellBlock Spell() => new() { Name = "S", Cast = new CastBlock { ManaCost = 5 }, Delivery = new ProjectileBlock { OnHit = [Heal] }, Eternal = new EternalSpell() };
    private static WandBlock Wand() => Json<WandBlock>("""{ "name": "W", "primary": { "cast": { "manaCost": 4 }, "delivery": { "type": "projectile", "onHit": [ { "heal": 1 } ] } } }""");

    private static (string, Func<ModBlocks, Made>) S<T>(string name, T block) where T : class, IBlock =>
        (name, mod => new Made(Compiler.Lower(mod, name, block).Handle, LeftOutBlocks.StandIn(mod, name, block, "why"), typeof(T)));

    public static TheoryData<string> Names() => new(Samples.Select(s => s.Name));

    [Theory, MemberData(nameof(Names))]
    public void A_left_out_block_has_the_ids_it_has_when_it_is_there(string name)
    {
        var (real, left, _) = Samples.Single(s => s.Name == name).Make(_mod);

        Assert.NotNull(left);
        Assert.IsType(real.GetType(), left);
        Assert.Equal((real.Guid, real.Id), (left.Guid, left.Id));
        Assert.NotEqual(0u, left.Id);
        if (real is not CreatureHandle) Assert.Equal(real.GameName, left.GameName);
        Assert.Equal(("why", null), (left.LeftOut, real.LeftOut));
        if (real is SpellHandle { Eternal: { } twin }) Assert.Equal(twin, ((SpellHandle)left).Eternal);
    }

    [Fact]
    public void Every_kind_with_a_stand_in_is_compared()
    {
        var here = Samples.Select(s => s.Make(_mod).Kind).ToHashSet();
        // a sound's GUID is the cook's, an NPC and a body of the mod's own need its files: compared below
        Assert.Empty(LeftOutBlocks.Plain.Except(here).Select(t => t.Name).Except([nameof(SoundBlock)]));
    }

    [Fact]
    public void A_sound_an_npc_and_a_creature_of_the_mods_own_body()
    {
        var sound = LeftOutBlocks.StandIn(_mod, "hum", new SoundBlock { Clips = ["a.wav"] }, "why")!;
        Assert.Equal(Compiler.SoundCue(Mod, "", "hum").Cue, sound.Guid);
        var npc = LeftOutBlocks.StandIn(_mod, "tobin", new NpcBlock { Name = "T", Body = Bodies.Fisher, Was = "old" }, "why")!;
        Assert.Equal((BlockIds.Derive(Mod, "npc", "old"), $"Kiln_{Mod}_old"), (npc.Guid, npc.GameName));

        var fox = (CreatureHandle)LeftOutBlocks.StandIn(_mod, "fox", new CreatureBlock { Body = new BodyBlock { Model = "models/fox.gltf" }, Was = "old" }, "why")!;
        Assert.Equal(BlockIds.Derive(Mod, "template", "old"), fox.Guid);
        // no left-out creature names a creature of the game: a mod that looks for its own by the template finds none, not every vukah
        var vukah = (CreatureHandle)LeftOutBlocks.StandIn(_mod, "chief", new CreatureBlock { Body = Bodies.Vukah }, "why")!;
        Assert.Equal((BlockIds.Derive(Mod, "creature", "chief"), $"{Mod}.chief", $"{Mod}.chief"), (vukah.Guid, vukah.Template, vukah.GameName));
    }
}
