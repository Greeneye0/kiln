// Made by tools/docs-site/snippets.py from docs/kiln/modding/registries/views.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_registries_views_1
{
    using Kiln.Registry;
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 17 "docs/kiln/modding/registries/views.md"


if (!RegistryViews.Available) return;                              // kiln.registry.view: every read below needs it
if (RegistryViews.Find("quest") is { } quests)
{
    foreach (var id in quests.Select("game:quest_*"))
    {
        var quest = quests[id];
        if (quest.TryGet<int>("xpReward", out var xp, out var why)) Log.Info($"{id.Value}: {xp} xp");
        else Log.Info(why);                                         // this entry has no value of it, in Kiln words
    }
    var reward = quests["game:quest_main"].Get<RegistryId>("rewardItems[0].item");   // another view's entry
}
var maxStack = RegistryViews.Find("items")!["game:material_t1_wood_logs"].Get<int>("maxStack");   // the registry's value
#line default
        }
    }
}

namespace DocSnippets.docs_modding_registries_views_2
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 105 "docs/kiln/modding/registries/views.md"
if (!RegistryViews.Available) return;                                                     // the views open after the stage
var templates = RegistryViews.Find("template")!;
var fireball = templates["game:projectile_player_staff_fireball_1"];
TimeSpan life = fireball.Get<TimeSpan>("components[lifeTime].lifeTime");                  // 5 s
double gravity = fireball.Get<double>("components[staticGravityModifier].modifier");      // 0.1
RegistryViewField comps = templates.Field("components")!;                                 // Element Variant, Kinds [...]
RegistryViewKind? kind = templates.Kind("components[lifeTime]");                          // that kind's fields
RegistryViewField row = templates.Field("components[lifeTime].lifeTime")!;                // CoveredBy "impacts.lifetime"
#line default
        }
    }
}

namespace DocSnippets.docs_modding_registries_views_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 135 "docs/kiln/modding/registries/views.md"
if (!Registries.Available) return;                                                        // kiln.registry.live
Registries.Change(stage => stage.View("template")["game:projectile_player_staff_fireball_1"]
    .Set("components[lifeTime].lifeTime", TimeSpan.FromSeconds(2.5)));                     // impacts.lifetime
#line default
        }
    }
}

namespace DocSnippets.docs_modding_registries_views_4
{
    using static DocSnippets.docs_modding_registries_views_4.Stubs;
    internal static class Stubs
    {
        public static System.Guid template => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 176 "docs/kiln/modding/registries/views.md"
// template: a GUID a live API gave you (Kiln.Spawn's Template of a spawned entity, a boss kill's template)
if (!RegistryViews.Available) return;                                                     // the views open after the stage
if (RegistryViews.Find("template") is { } templates && templates.Select("guid:" + template) is [var id, ..])
    Log.Info($"{id.Value}: level {templates[id].Get<int>("components[level].dataStorage[0]")}");
#line default
        }
    }
}
