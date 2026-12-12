// Made by tools/docs-site/snippets.py from docs/kiln/services/server-characters.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_server_characters_1
{
    public sealed partial class Snippet : Mod
    {
#line 153 "docs/kiln/services/server-characters.md"
[Subscribe]
void ChooseProfile(ServerCharacterCreatingEvent e)
{
    if (e.Key.Account != 123456789UL)
        return;

    var profile = CharacterProfiles.Load("builder");
    if (profile is not null)
        e.Profile = profile;
}
#line default
    }
}
