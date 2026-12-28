// Made by tools/docs-site/snippets.py from agent/skills/kiln-modding/references/api-ui.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.skill_api_ui_1
{
    public sealed partial class Snippet : Mod
    {
#line 212 "agent/skills/kiln-modding/references/api-ui.md"
private readonly UiScrollList _list = new();          // one per list, kept across frames
private readonly List<string> _homes = new() { "Harbour", "Ridge" };

public override void OnLoad()
{
    var screen = Ui.Screen("Homes", ui =>
    {
        if (!_list.Begin(ui, "homes", _homes.Count, 60)) return;
        foreach (var i in _list.Visible)                  // only the rows on screen
            if (ui.ListRow("home" + i, new UiRowContent { Title = _homes[i] }, new() { Selected = i == _list.Selected }))
                _list.Selected = i;
        _list.End();
    });
    KeyBindings.Register("mymod.homes", "F8", () => screen.Toggle(), "My homes");
}
#line default
    }
}

namespace DocSnippets.skill_api_ui_2
{
    using static DocSnippets.skill_api_ui_2.Stubs;
    internal static class Stubs
    {
        public static Task scene => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 303 "agent/skills/kiln-modding/references/api-ui.md"
if (!Ui.GameHud.PlayDisplayAvailable) return;
using var hold = Ui.GameHud.HidePlayDisplay();
await scene;
#line default
        }
    }
}

namespace DocSnippets.skill_api_ui_3
{
    using static DocSnippets.skill_api_ui_3.Stubs;
    internal static class Stubs
    {
        public static void Cast() { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 319 "agent/skills/kiln-modding/references/api-ui.md"
var keys = KeyBindings.RegisterSlots("cast", "F", new Dictionary<string, string> { ["keyboard.second"] = "G" }, () => Cast());
#line default
        }
    }
}
