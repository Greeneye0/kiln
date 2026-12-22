// SPDX-License-Identifier: MIT
// A held spell's own choices (cast.channel.shroudFatigue and cast.vfx on a held cast, since 1.0.0), checked in what the block lowers to. The game brings
// Shroud Fatigue with its Shroud Beam from three places (the cast's ApplyBuffEvent, the item's appliedBuff, its Time in the Shroud config), and draws
// the charge-up with the item's hand template: each is read in the JSON here. What a player sees and gets is a lab's.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class HeldSpellLookTests : IDisposable
{
    private const string ShroudTime = "impactValues.0xbc3567e0";
    private const string CastBuff = "events[ApplyBuffEvent#0].buffTypeOverride";
    private const string Fog = "8685a499-da08-4290-8f1c-686e34c85699";     // VFX_Ability_Casting_Fog: no colour parameter
    private const string Water = "51848ab4-3d31-4528-a34b-6a08c87b4849";   // VFX_Ability_Casting_Water: color

    private readonly IModsBackend? _mods = ModsBackend.Current;
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly ModList _list = new();

    public HeldSpellLookTests() => ModsBackend.Current = _list;

    public void Dispose()
    {
        (ModsBackend.Current, Backend.Current) = (_mods, _backend);
        foreach (var c in _list.Contexts) c.Retire();
    }

    private static string Held(string channel = "{}", string cast = "", string more = "", string delivery = """{ "type": "beam", "effects": [ { "heal": 1 } ] }""") =>
        $$"""{ "name": "Lance", "cast": { {{cast}} "channel": {{channel}} }, {{more}} "delivery": {{delivery}} }""";

    // a mod made for a mod API: what kilnBuild.api, else the floor of apiVersion, reads in its kiln.mod.json; null: neither reads
    private ModBlocks Mod(string? builtFor = "1.0.0")
    {
        var id = $"held-{_list.Contexts.Count}";
        var info = new ModInfo(id, id, "1", "");
        var context = HostAccess.CreateContext(info, (ulong)(9300 + _list.Contexts.Count), "");
        context.BuiltForApi = builtFor is null ? null : Version.Parse(builtFor);
        _list.Add(new ModEntry(id, id, "1", "", ModSide.Server, ModState.Loaded, null, [], 0, info), context);
        return new(id, 1) { ManifestClients = "mod" };
    }

    private static Lowered Lower(ModBlocks mod, string json) => Compiler.Lower(mod, "lance", BlockJson.Parse<SpellBlock>(json)).Low;

    // what kiln.log would say when the block is committed
    private List<string> Said(Lowered low)
    {
        var said = new Lines(Backend.Current);
        Backend.Current = said;
        low.RunAfterCommitForTests();
        Backend.Current = _backend;
        return said.Text;
    }

    private static void KeepsTheFatigue(Lowered low)
    {
        Assert.Null(low.Json["itemRules"]!["equipment.appliedBuff"]);
        Assert.Null(low.Json["itemRules"]![ShroudTime]);
        Assert.Null(low.Json["sequences"]![0]!["fields"]![CastBuff]);
    }

    private static void HasNoFatigue(Lowered low)
    {
        Assert.Equal("none", (string?)low.Json["itemRules"]!["equipment.appliedBuff"]);
        Assert.Equal(0, (int)low.Json["itemRules"]![ShroudTime]!);
        Assert.Equal("none", (string?)low.Json["sequences"]![0]!["fields"]![CastBuff]);
        Assert.DoesNotContain("0x33f9a06c", low.Json["itemRules"]!["uiValues"]!.ToJsonString());   // the Time in the Shroud row
    }

    // ---- Shroud Fatigue -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("1.4.0")]
    public void A_held_spell_of_a_mod_made_for_1_0_brings_no_Shroud_Fatigue_unless_it_says_so(string builtFor)
    {
        var low = Lower(Mod(builtFor), Held());
        HasNoFatigue(low);
        Assert.DoesNotContain(Said(low), l => l.Contains("shroudFatigue"));
    }

    [Theory]
    [InlineData("0.2.71", "0.2.71")]
    [InlineData(null, "(not known)")]
    public void A_mod_made_before_1_0_that_says_nothing_keeps_it_and_is_told_once(string? builtFor, string shown)
    {
        var mod = Mod(builtFor);
        var low = Lower(mod, Held());
        KeepsTheFatigue(low);
        var line = Assert.Single(Said(low), l => l.Contains("shroudFatigue"));
        Assert.Contains(mod.Id, line);
        Assert.Contains($"made for mod API {shown}, before 1.0", line);
    }

    [Theory]
    [InlineData("0.2.71", false)]
    [InlineData("1.0.0", false)]
    [InlineData("0.2.71", true)]
    [InlineData("1.0.0", true)]
    public void What_the_mod_says_wins_whatever_it_was_made_for(string builtFor, bool fatigue)
    {
        var low = Lower(Mod(builtFor), Held($$"""{ "shroudFatigue": {{(fatigue ? "true" : "false")}} }"""));
        if (fatigue) KeepsTheFatigue(low); else HasNoFatigue(low);
        Assert.DoesNotContain(Said(low), l => l.Contains("shroudFatigue"));
    }

    [Fact]
    public void Without_the_fatigue_a_Time_in_the_Shroud_bonus_of_the_mods_own_still_applies()
    {
        const string Bonus = """ "bonus": { "shroud-time": 30 }, """;
        var with = (double)Lower(Mod(), Held("""{ "shroudFatigue": true }""", more: Bonus)).Json["itemRules"]![ShroudTime]!;
        var without = Lower(Mod(), Held("""{ "shroudFatigue": false }""", more: Bonus)).Json["itemRules"]!;
        Assert.NotEqual(0, with);
        Assert.Equal(with, (double)without[ShroudTime]!);
        Assert.Contains("0x33f9a06c", without["uiValues"]!.ToJsonString());
    }

    [Fact]
    public void A_spell_that_is_not_held_is_as_before()
    {
        var low = Lower(Mod(), """{ "name": "Bolt", "cast": { "manaCost": 5 }, "delivery": { "type": "projectile", "onHit": [ { "heal": 1 } ] } }""");
        Assert.Null(low.Json["itemRules"]!["equipment.appliedBuff"]);
        Assert.Null(low.Json["itemRules"]![ShroudTime]);
        Assert.Null(low.Json["chargeLook"]);
    }

    // OnBoot's definitions are compiled before any loaded mod lists the mod: the boot request says what the mod was made for
    [Theory]
    [InlineData("1.0.0", "none")]
    [InlineData("0.2.71", null)]
    [InlineData(null, null)]
    public void A_held_spell_staged_in_OnBoot_follows_the_API_the_boot_request_says(string? builtFor, string? buff)
    {
        var boot = new BootContext("boot-held", 1, BootRoles.DedicatedServer, new UnavailableGameData());
        Assert.True(BootDefinitions.For(boot).Define("lance", BlockJson.Parse<SpellBlock>(Held())).Ok);
        var request = new JsonObject
        {
            ["id"] = "boot-held", ["clients"] = "mod", ["dir"] = null, ["builtFor"] = builtFor,
            ["staged"] = new JsonArray(boot.Staged.Select(s => (JsonNode)new JsonObject { ["kind"] = s.Kind, ["key"] = s.Key, ["json"] = s.Json }).ToArray()),
        };
        var answer = JsonNode.Parse(BootLowering.LowerOwner(request.ToJsonString()))!;
        Assert.True((bool)answer["ok"]!, (string?)answer["reason"]);
        var cast = answer["docs"]!["content"]!.AsArray().Single(d => (string?)d!["document"]!["section"] == "sequences")!["document"]!["definition"]!;
        Assert.Equal(buff, (string?)cast["fields"]![CastBuff]);
    }

    // ---- The charge-up --------------------------------------------------------------------------------------------

    private static JsonNode ChargeTemplate(Lowered low)
    {
        var template = low.Json["templates"]!.AsArray().Single(t => ((string?)t!["name"])!.EndsWith(".charge"))!;
        Assert.Equal((string?)template["guid"], (string?)low.Json["items"]![0]!["refs"]!["equipment.visualEntity"]);
        Assert.Equal((string?)template["name"], (string?)low.Json["chargeLook"]!["template"]);
        return template;
    }

    [Fact]
    public void A_held_casts_vfx_is_its_charge_up_on_a_copy_of_the_Shroud_Beams_hand_template()
    {
        var low = Lower(Mod(), Held(cast: """ "vfx": "game:VFX_Ability_Casting_Water", """));
        var template = ChargeTemplate(low);
        Assert.Equal("VFX_Ability_Casting_Fog", (string?)template["base"]);
        Assert.Equal("Root", (string?)template["fields"]!["VfxComponent.slot"]);
        Assert.Equal("none", (string?)template["fields"]!["VfxComponentResource.vfx"]);   // a game VFX by name: filled in once the game's data is there
        Assert.Equal("game:VFX_Ability_Casting_Water", (string?)low.Json["chargeLook"]!["vfx"]);
        Assert.Contains(low.VfxLates, l => l.Late.Vfx.GameName == "VFX_Ability_Casting_Water");
        // the release is the channel's: no VFX event of its own in the cast
        Assert.DoesNotContain("VfxNotifierEvent", low.Json["sequences"]![0]!.ToJsonString());
    }

    [Fact]
    public void A_Fireball_looks_charge_up_is_copied_from_the_Fireballs_hand_template()
    {
        var low = Lower(Mod(), Held(cast: """ "vfx": "game:VFX_Ability_Casting_Water", """, delivery: """{ "type": "beam", "look": "fireball", "effects": [ { "heal": 1 } ] }"""));
        Assert.Equal("VFX_Ability_Casting_Fire", (string?)ChargeTemplate(low)["base"]);
    }

    [Fact]
    public void The_charge_up_takes_the_mods_own_vfx_and_then_every_player_needs_the_mod()
    {
        var mod = Mod();
        var glow = Compiler.Lower(mod, "glow", new VfxBlock { Particles = [new ParticleBlock { Burst = 8, Lifetime = 0.5f }] }).Handle;
        mod.Handles["glow"] = glow;
        var low = Lower(mod, Held(cast: """ "vfx": "glow", """));
        Assert.Equal(glow.Guid.ToString(), (string?)ChargeTemplate(low)["fields"]!["VfxComponentResource.vfx"]);
    }

    [Fact]
    public void A_tint_on_a_charge_up_effect_that_takes_a_colour_is_written_and_one_without_is_refused()
    {
        var low = Lower(Mod(), Held(cast: $$""" "vfx": { "name": "game:{{Water}}", "tint": "#ff0000" }, """));
        var template = ChargeTemplate(low);
        Assert.Equal(Water, (string?)template["fields"]!["VfxComponentResource.vfx"]);
        Assert.Contains(Vfx.TemplateParametersComponent, template["addComponents"]!.AsArray().Select(x => (string)x!));
        Assert.Equal(0xff0000ffu, (uint)template["fields"]!["VfxParametersTemplateComponent.parameters.data[6]"]!);
        var e = Assert.Throws<BlockError>(() => Lower(Mod(), Held(cast: $$""" "vfx": { "name": "game:{{Fog}}", "tint": "#ff0000" }, """)));
        Assert.Equal("cast.vfx.parameters", e.Field);
    }

    // Since 0.2.0-dev.33.27 a placed delivery has a launch speed that is not zero, so that the game does not take the staff's. A held beam follows the
    // staff itself and keeps its zero, whatever a held cast can say since 1.0; the same words on a cast that is not held change nothing for its zone.
    [Theory]
    [InlineData("{}", "")]
    [InlineData("""{ "shroudFatigue": true }""", "")]
    [InlineData("{}", """ "vfx": "game:VFX_Ability_Casting_Water", """)]
    public void A_held_beam_keeps_its_zero_launch_speed_with_a_look_and_fatigue_of_its_own(string channel, string cast)
    {
        const string launch = "equipment.placedEntityLocalSpawnVelocity.z";
        var held = Assert.Single(Lower(Mod(), Held(channel, cast)).Json["items"]!.AsArray())!["fields"]!;
        Assert.Equal(0, Convert.ToDouble(held[launch]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));

        var zone = Lower(Mod(), $$"""{ "name": "Mist", "cast": { {{cast}} "manaCost": 5 }, "delivery": { "type": "zone", "at": "aim", "radius": 3, "seconds": 9, "effects": [ { "heal": 1 } ] } }""");
        var placed = Assert.Single(zone.Json["items"]!.AsArray())!["fields"]!;
        Assert.Equal(Compiler.PlacedLaunchSpeed, Convert.ToDouble(placed[launch]!.ToString(), System.Globalization.CultureInfo.InvariantCulture), 6);
    }

    [Fact]
    public void Without_a_cast_vfx_the_hand_is_the_games_own_and_a_spell_reads_back_what_it_said()
    {
        var low = Lower(Mod(), Held());
        Assert.Equal("item:" + Compiler.ChannelStarter, (string?)low.Json["items"]![0]!["refs"]!["equipment.visualEntity"]);
        Assert.Null(low.Json["chargeLook"]);
        var said = BlockJson.Parse<SpellBlock>(Held("""{ "shroudFatigue": false }""", """ "vfx": "game:VFX_Ability_Casting_Water", """));
        Assert.False(said.Cast.Channel!.ShroudFatigue);
        Assert.Equal("game:VFX_Ability_Casting_Water", said.Cast.Vfx!.Name);
        Assert.Null(BlockJson.Parse<SpellBlock>(Held()).Cast.Channel!.ShroudFatigue);
    }

    private sealed class ModList : IModsBackend
    {
        private readonly List<ModEntry> _entries = [];
        public readonly List<ModContext> Contexts = [];

        public void Add(ModEntry entry, ModContext context)
        {
            _entries.Add(entry);
            Contexts.Add(context);
        }

        public IReadOnlyList<ModEntry> All => _entries;
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => _entries.Find(e => e.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    private sealed class Lines(IKilnBackend inner) : IKilnBackend
    {
        public readonly List<string> Text = [];
        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
        public bool OnServerWorldThread => inner.OnServerWorldThread;
        public ulong OwnerCreate(string id) => inner.OwnerCreate(id);
        public bool CanRevokeOwners => inner.CanRevokeOwners;
        public void OwnerRevoke(ulong owner) => inner.OwnerRevoke(owner);
        public void Log(ulong owner, LogLevel level, string text) => Text.Add(text);
    }
}
