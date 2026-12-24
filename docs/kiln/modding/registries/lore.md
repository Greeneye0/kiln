# The `lore` registry

<!-- Generated from schema/registry/lore.json by tools/registrygen/registrygen.py. Do not edit. -->

The game's lore notes: every page of its journal, and the note of every readable object in the world that the journal holds no page for. A mod replaces a note's title and text (SetTexts, or a data pack's gameTexts edit), per language, at the start or while the game runs.

Schema version 0.1.0, experimental (KILNX031: may change in any release until it is marked stable). C# entry type `Kiln.Registry.LoreEntry`. What registries are, the stages, the conflict rules and how ids are made: [README](README.md).

Edits per call: 4,096. One `OnRegistry` callback (one phase of one entry point) or one `Registries.Change` takes at most this many edits of this registry; a call with more is refused whole, with the reason in kiln.log and registry.json, and nothing of it applies (the other calls do). The default for a registry whose schema declares none (4,096).

## Ids

- Game entries: `game:lore_<8 hex digits of a journal page's id> | game:lore_<object template name>`. Mod entries: `(none)`. All ids are lower case. The mod ids `game` and `kiln` are reserved: no mod's entries use them.
- A journal page is lore_ and its page id as eight lower-case hexadecimal digits. A note only an object in the world holds (a plaque, a signpost, a scroll the journal has no page for) is lore_ and the object's template name in lower case. The id is the same in every language, on clients and on dedicated servers. LoreNotes.All() and LoreNotes.Find(...) list them with their titles and texts.
- Names: `DisplayName` (never empty; [display names](../display-names.md)) is the title the note shows now (a mod's first, else the game's own), else a name made from its id.

## Fields

None. An entry has its shown texts alone (below).

## Entries

- Add (stage add, id `<your mod id>:<name>`): no. Lore notes are the game's own; change a note's title or text with SetTexts.
- Shown texts: an alter or final edit with `select` (one exact game id), `"gameTexts": true` and no field overrides `name` and `description` per language (`{"en": ..., "de": ...}`).
- Remove: no. Character saves record the pages a player has found by their ids.
- Raw game paths in edits (the Advanced tier): refused.

## Edit it from a data pack

Since 0.2.0-dev.33.30. A `content/*.json` file of your mod gives a note your title and text, with no code:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      {
        "registry": "lore",
        "select": "game:lore_1a2b3c4d",
        "gameTexts": true,
        "name": { "en": "A new title", "de": "Ein neuer Titel" },
        "description": "The new text."
      }
    ]
  }
}
```

`name` is the note's title, `description` its text: give one of them or both. `select` is one exact id and `"gameTexts": true`
says that you mean a note of the game's. `lore_1a2b3c4d` stands for the note's id ([Views](#views) lists them).

## Edit it from C#

One line, at the start:

```csharp
stage.Lore.SetTexts(RegistryId.Game("lore_1a2b3c4d"), new RegistryTexts
{
    Name = new() { ["en"] = "A new title", ["de"] = "Ein neuer Titel" },
    Description = "The new text.\nIt may be as long as you like.",
});
```

The same call in `Registries.Change` takes effect while the game runs and can be taken back. Open the note again to see it.

```csharp
if (!Capabilities.Is("kiln.registry.live")) return;   // changes while running need it
var change = Registries.Change(stage => stage.Lore.SetTexts(RegistryId.Game("lore_1a2b3c4d"),
    new RegistryTexts { Description = "The door is open now." }));
if (!change.Result.Ok) Log.Warn($"lore: {change.Result.Reason}");
// later
var back = change.Revert();
if (!back.Ok) Log.Warn($"lore: {back.Reason}");
```

**Languages.** The game's language picks its own key (`de-de`), then its primary language (`de`), then `en`, then `*`. So a text
given in English shows to every player you gave nothing else. A note given only in German (no `en`, no `*`) keeps the game's own
text in every other language. A string without a language (`Name = "A new title"`) is every language's, and it replaces the texts an
earlier mod gave in any language.

## Views

`LoreNotes` lists every note with its id, its title, the collection it is in and its text, and says what mods changed. This is
where a note's id comes from:

```csharp
await LoreNotes.LoadAsync();                          // the game's texts, in the player's language
foreach (var note in LoreNotes.Find("Flame"))         // or LoreNotes.All()
    Log.Info($"{note.Id} | {note.Collection} | {note.DisplayName}");

var one = LoreNotes.Get(RegistryId.Game("lore_1a2b3c4d"));
Log.Info($"{one.Title} (the game's: {one.OriginalTitle}; changed by: {one.TitleChangedBy ?? "nobody"})");
```

`Title` and `Text` are what the note shows now, `OriginalTitle` and `OriginalText` what the game's own says; they keep the game's
markup, `DisplayName` is the title without it. A dedicated server has no game texts (the game ships them with the client only):
there the list has the ids, and a title made from the id until a mod gives one.

## Worked example

A whole mod: it rewrites a note at the start, and `/notes` in the game's chat writes every note's id and title to kiln.log. Make a
project with `dotnet new kiln-mod -n MyLore` ([mdk](../mdk.md)) and add this to `MyLore.csproj`, below the group that is there:

```xml
<PropertyGroup>
  <KilnSide>both</KilnSide>  <!-- also in the player's own game (see In multiplayer) -->
  <KilnServices>Registry;Chat</KilnServices>
  <NoWarn>$(NoWarn);KILNX031</NoWarn>  <!-- the registries are experimental: names can still change -->
</PropertyGroup>
```

This is all of `MyLoreMod.cs`. Run it once, type `/notes`, look the note's id up in kiln.log and put it in place of `lore_1a2b3c4d`:

```csharp
using Kiln;
using Kiln.Registry;

public sealed class MyLoreMod : Mod
{
    public override void OnLoad()
    {
        _ = LoreNotes.LoadAsync();                    // reads the game's texts in the background
        Commands.Register("notes", command =>
        {
            foreach (var note in LoreNotes.All())
                Log.Info($"{note.Id} | {note.Collection} | {note.DisplayName}");
            command.Reply("The list is in kiln.log.");
        });
    }

    public override void OnRegistry(RegistryContext context)
    {
        if (!Registries.Available || context.EntryPoint != RegistryEntryPoint.GameStart) return;
        Registries.For(context).Alter(stage => stage.Lore.SetTexts(RegistryId.Game("lore_1a2b3c4d"),
            new RegistryTexts { Name = "A new title", Description = "The new text." }));
    }
}
```

## In multiplayer

A mod with `<KilnSide>both</KilnSide>` changes the notes for the players who have it installed. To give the texts to every Kiln
player who joins a dedicated server, make it a mod of the server instead: `<KilnSide>server</KilnSide>` with
`<KilnClients>kiln</KilnClients>` (`"side": "server"`, `"clients": "kiln"` in kiln.mod.json). The server then sends its note texts to
joining Kiln players, live changes and their reverts too (the content channel); a player's own mod goes over the server's, language
by language. Such a server lets players without Kiln in only with `modSync: off` in network.json ([network](../../network.md)); they
see the game's own texts.

## Known limits

- When two mods change one note, the later one wins, language by language and for the title and the text on their own, as with
  item names. A live change goes over the start's. kiln.log and registry.json name the mods.
- Kiln sets no length limit of its own on a note's title or text. A server's texts travel with content sync, so they count against
  its size setting (`maxContentKiB`, 8 MiB unless the server raises it): past it the lore texts are not sent, which the server's log
  says with the sizes. A game client keeps at most 64 MiB of replaced texts in one run.
- A note the game does not have is refused; the reason names ids like it.
- A few notes are unused leftovers with no title or no text in the game: their `OriginalTitle` or `OriginalText` is empty after
  `LoadAsync`. Pick one that has both.
- A title or a text is never empty: leave it out to keep the game's.
- A data pack's texts are read when the game starts; a changed file shows at the next start.
- Some objects in the world share one title in the game's data (several plaques, for one). Changing it changes all of them; kiln.log
  says so. One object (`lore_prop_ancient_obelisk`) has one text for its title and its body, so both change together.
- Saves are not changed: which pages a player has found stays the game's. Switching the mod off or removing it brings the game's
  own texts back.
- Voice lines and other sounds stay the game's.
- A game client shows the changes where `Capabilities.Is("registry.lore.game_texts")` is true.
