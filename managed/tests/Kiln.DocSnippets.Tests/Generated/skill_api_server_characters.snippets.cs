// Made by tools/docs-site/snippets.py from agent/skills/kiln-modding/references/api-server-characters.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.skill_api_server_characters_1
{
    public sealed partial class Snippet : Mod
    {
#line 19 "agent/skills/kiln-modding/references/api-server-characters.md"
private readonly HashSet<ulong> participants = new();

[Subscribe]
void ChooseStart(ServerCharacterCreatingEvent e)
{
    if (!participants.Contains(e.Key.Account)) return;
    if (CharacterProfiles.Load("tournament") is { } profile)
        e.Profile = profile;
}
#line default
    }
}
