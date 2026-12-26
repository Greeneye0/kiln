// Made by tools/docs-site/snippets.py from docs/kiln/services/rules.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_rules_4
{
    using static DocSnippets.docs_services_rules_4.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 783 "docs/kiln/services/rules.md"
Rules.Apply(player, new PlayerRules { TravelFromShroud = true, TravelUnderWater = true });
var check = Teleport.CanTravel(player);   // server, tick thread: Allowed, Refused, GameRefused, Mounted
#line default
        }
    }
}

namespace DocSnippets.docs_services_rules_5
{
    using static DocSnippets.docs_services_rules_5.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 810 "docs/kiln/services/rules.md"
Rules.Apply(player, new PlayerRules { TravelWaitForGround = true });
#line default
        }
    }
}

namespace DocSnippets.docs_services_rules_6
{
    using static DocSnippets.docs_services_rules_6.Stubs;
    internal static class Stubs
    {
        public static PlayerRef player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 889 "docs/kiln/services/rules.md"
Rules.Apply(player.Entity.Id, new PlayerRules
{
    GlideBoost = new GlideBoostRule
    {
        MinSpeed = 14,      // never slower than this over the ground
        DiveThrust = 10,    // nose down: this much more, m/s²
        DiveMaxSpeed = 55,  // up to this
    },
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_rules_7
{
    using static DocSnippets.docs_services_rules_7.Stubs;
    internal static class Stubs
    {
        public static PlayerRef player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1039 "docs/kiln/services/rules.md"
Rules.Apply(player.Entity.Id, new PlayerRules
{
    GlideTurn = new GlideTurnRule
    {
        FactorWhileBack = 2.5,     // turn 2.5x faster while Back is held, pitch stays the game's
        DiveOnHeldForward = true,  // a Forward held through the take-off dives at once
    },
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_rules_8
{
    using static DocSnippets.docs_services_rules_8.Stubs;
    internal static class Stubs
    {
        public static PlayerRef player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1162 "docs/kiln/services/rules.md"
// three jumps in the air for everyone, and a jump out of a fall leaves the character going up at 8 m/s or more
RuleSet jumps = Rules.Apply(RuleScope.Everyone, new PlayerRules { AirJumps = 3, AirJumpSpeed = 8 });

// on the server: this player gets the jumps it has used back, without landing
var key = PlayerKeys.Of(player);
if (Gate.Read(CharacterState.AirJumpsUsed, key) > 0)
    _ = Gate.Write(CharacterState.AirJumpsUsed, key, 0);

// when the mod's effect ends
jumps.Dispose();
#line default
        }
    }
}

namespace DocSnippets.docs_services_rules_9
{
    using static DocSnippets.docs_services_rules_9.Stubs;
    internal static class Stubs
    {
        public static PlayerRef player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1207 "docs/kiln/services/rules.md"
// three updrafts in every flight for everyone, each at least a second after the last
RuleSet lifts = Rules.Apply(RuleScope.Everyone, new PlayerRules { UpdraftsPerFlight = 3 });

// on the server: end the updraft that is lifting this player, and let them start over without landing
if (PlayerStates.InUpdraft(player.Entity.Id))
    PlayerStates.EndUpdraft(player.Entity.Id);
_ = Gate.Write(CharacterState.UpdraftUsed, PlayerKeys.Of(player), false);

// when the mod's effect ends
lifts.Dispose();
#line default
        }
    }
}

namespace DocSnippets.docs_services_rules_10
{
    using static DocSnippets.docs_services_rules_10.Stubs;
    internal static class Stubs
    {
        public static PlayerRef player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1243 "docs/kiln/services/rules.md"
// this player lands on their feet after a glide, without the game's roll
RuleSet stand = Rules.Apply(player.Entity.Id, new PlayerRules { NoLandingRoll = true });

// when the mod's effect ends
stand.Dispose();
#line default
        }
    }
}
