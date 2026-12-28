# Signs players can write on (since 1.0)

A placed thing of your mod can have **text places**: rectangles on its surface where text stands. Players type it in the game,
or your mod sets it, and both can [format it](#format-a-text). It lies flat on the wood, a wall in front hides it, it can be read
at night, every player with Kiln 1.0 sees
it, and it is saved with the world. A shop sign, a grave, a label on a chest, a notice board, a signpost with two sides.

## A whole mod

This example uses a wall banner so you can try it without a model file. Press E, type and choose Write.

```csharp
using System.Numerics;
using Kiln;

public sealed class SignMod : Mod
{
    public override void OnLoad() => Blocks.Define("hanging-sign", new PropBlock
    {
        Name = "Hanging Sign",
        Visual = new VisualBlock { Like = "Prop_Decoration_T4_Banner_Wall" },
        Placement = new PlacementBlock { On = Surface.Wall },
        Recipe = new RecipeBlock { Needs = { ["Material_T1_Twigs"] = 4 } },
        Texts = [new TextPlace { At = new Vector3(0, 0.3f, 0.04f), Width = 0.8f, Height = 0.35f }],
        OnInteract = new InteractBlock { Prompt = "Write", Write = "text" },
    });
}
```

The same without code, `blocks/sign.json`:

```json
{ "format": 1,
  "props": {
    "hanging-sign": {
      "name": "Hanging Sign",
      "visual": { "like": "Prop_Decoration_T4_Banner_Wall" },
      "placement": { "on": "wall" },
      "recipe": { "needs": { "Material_T1_Twigs": 4 } },
      "texts": [ { "at": [0, 0.3, 0.04], "width": 0.8, "height": 0.35 } ],
      "onInteract": { "prompt": "Write", "write": "text" }
    } } }
```

For a wooden sign, replace `Like` with `Model = "models/sign.glb"`, cook the model and adjust the rectangle to its face.
Kiln finds the file in JSON. For C# add a model step in `assets/cook.json`. Each player needs the cooked model.

Props, stations, containers, doors, beds and seats can all have texts. `Write` replaces the usual E action unless you supply
`Plays`. Checks and effects still run. To keep E for a door or chest, omit `Write` and call `PlacedTexts.Ask` from a command or tool.

## The text place

| Field | Default | Meaning |
|---|---|---|
| `At` | required | The rectangle's centre, metres from the model's origin: x right, y up, z to the model's front. On the surface or a few millimetres before it |
| `Width`, `Height` | required | Its size in metres |
| `Name` | `"text"` | For more than one on a thing. The save keeps the text under this name: a new name is a new, empty place |
| `Facing`, `Up` | (0, 0, 1), (0, 1, 0) | Where the text looks, and where the top of a letter points. For the back of a sign `Facing = (0, 0, -1)`; flat on a table `Facing = (0, 1, 0)`, `Up = (0, 0, -1)` |
| `Font` | `Game` | The game's font, regular, bold, italic or both; `Default` is the font of the player's Kiln windows |
| `Color` | by `SurfaceBrightness` | The paint. `#rrggbbaa` for thin paint. Without one Kiln takes a dark brown (`#2a1a10`), or on a board darker than 0.35 a light cream (`#e8dcc0`). `Paint` reads which |
| `Formatting` | true | Players and mods can [format the text](#format-a-text). False: tags are letters like any other and the window has no buttons for them |
| `Lines` | 3 | How many lines there can be, wrapped ones too (1 to 65,535) |
| `MaxLetters` | 80 | How many letters a player can type (1 to 16,000 per message), tags not counted. The server cuts what is longer |
| `LetterSize` | as `Lines` fit the height | The largest letters, in metres |
| `SmallestLetters` | 0.02 | A long text shrinks to this, then ends in "…" |
| `Wrap` | true | Too long a line goes on in the next. False: it shrinks |
| `Align` | `Center` | `Left`, `Center`, `Right`. A line can have [its own](#format-a-text) |
| `Glows` | false | It shines by itself, also at night: neon, magic runes |
| `NightBrightness` | 0.35 | How bright the letters stay in the dark, 0 to 1, so that they can be read from a few metres. They turn paler than their paint, with a thin edge, and light nothing up. By day nothing changes. 0: as dark as the board. Not used with `Glows` |
| `SurfaceBrightness` | 0.45 | How bright the board is in daylight (0.0625 to 1). Try 0.8 for white plaster, 0.2 for black iron. Raise it if the text looks too bright |
| `SeenFrom` | 24 | Metres. It fades over the last fifth |
| `DepthBias` | 0.05 | Metres that rough wood may stick out and still not hide the text |
| `Writers` | `Builders` | Who may type: whoever may build there, or `Everyone` |

Two sides are two places, each with its own name and its own text:

```csharp
using System.Numerics;

TextPlace[] sides =
[
    new TextPlace { Name = "front", At = new Vector3(0, 0.3f, 0.04f), Width = 0.8f, Height = 0.35f, Lines = 2 },
    new TextPlace { Name = "back", At = new Vector3(0, 0.3f, -0.04f), Width = 0.8f, Height = 0.35f, Lines = 2, Facing = new Vector3(0, 0, -1) },
];
// Texts = sides, in the PropBlock
```

**Dark or light paint?** Without a `Color` Kiln picks the one that can be read on `SurfaceBrightness`, so give a dark board its
real value. Your own `Color` stays as you wrote it, also dark brown on dark wood.

**To find the numbers,** put the rectangle on the board in Blender and read its centre and size. The prop's axes are the game's:
y up, z to the front (glTF's as they are; in Blender the front is -Y).

## Format a text

Players use the buttons of the text window; a mod writes the same tags with `Set`:

| Tag | Does |
|---|---|
| `[left]`, `[center]`, `[right]` | at the start of a line: where this line stands, all its wrapped parts too. Without one: the place's `Align` |
| `[b]`...`[/b]`, `[i]`...`[/i]` | bold and italic, also inside each other and over several lines. A font without that cut draws its regular one |
| `[color=#aa3311]`...`[/color]` | paint. Inside another one, the outer paint goes on after it |
| `• ` | no tag, just the letter: a line that starts with it goes on under its text when it wraps |

```csharp
public void WriteMenu(EntityId board)
{
    PlacedTexts.Set(board, "[center][b]The Copper Kettle[/b]\n• Bread and cheese\n• [color=#aa3311]Honey cake[/color]\n[right][i]open until dusk[/i]");

    string? typed = PlacedTexts.Get(board);       // with its tags, as it was written
    string? words = PlacedTexts.GetPlain(board);  // "The Copper Kettle\n• Bread and cheese\n..." for a log or a search
}
```

- Tags can be written in small or capital letters. Anything that is no whole tag stays on the sign as it was typed: an unknown one, one that is
  never closed or never opened, a broken colour, `[center]` in the middle of a line. So a typing mistake never hides a text.
- Tags do not count as letters. The server still bounds how much of them one text can hold.
- `Formatting = false` turns all of it off for a place: `[b]` stands there as `[b]`, in the window and for `Set`.
- Whether the letters glow stays yours (`Glows`), not the player's.

## From code

`PlacedTexts` works on the server, on the tick thread.

```csharp
public void Examples(Player player, EntityId sign)
{
    PlacedTextChange set = PlacedTexts.Set(sign, "Smithy\nopen until dusk");
    if (!set.Ok) Log.Info($"not written: {set.Outcome.DisplayName()} ({set.Message})");

    string? text = PlacedTexts.Get(sign);                  // null: nothing stands there
    PlacedTexts.Clear(sign);
    foreach (PlacedText t in PlacedTexts.All()) Log.Info($"{t.Entity} {t.Place}: {t.Plain}");

    // Replace the block's Writers rule so only admins can edit this sign.
    PlacedTexts.Ask(player.Entity, sign, "text", new TextWriteOptions { Title = "Your shop", MayWrite = p => p.IsAdmin });
}
```

**Refuse or change a text** before it is there, and hear of it after:

```csharp
[Subscribe]
public void OnWriting(PlacedTextChangingEvent e)
{
    // Plain: the words without the tags, so that "ht[b][/b]tp" is found too
    if (e.Plain.Contains("http", StringComparison.OrdinalIgnoreCase))
    {
        e.Reason = "No links on signs.";
        e.Cancel();
    }
}

[Subscribe]
public void OnWritten(PlacedTextChangedEvent e) => Log.Info($"{e.Player} wrote \"{e.Plain}\" on {e.Entity} (it said \"{e.Old}\")");
```

`Set` asks the same event with no player by default. Undo and redo restore approved text without asking again.
The mod's `Reason` goes to the caller and logs. Players see a translated refusal without any private details from the event.

## What players type

- **Plain letters of every language.** Control and format characters go (also those that turn a neighbour's text around), a tab
  becomes a space, spaces at the ends of lines go. Only the [tags above](#format-a-text) mean something; nothing in a text is
  a command, and `<b>` stands there as `<b>`.
- **The window** opens with room for every line the sign takes, as far as the screen allows. The player can make it larger or
  smaller, and Kiln remembers its size and place. The buttons work on what is marked, else on the caret's line (bold and italic
  put their two tags around the caret), and Ctrl+Z takes back what they did. A small view shows the text as it will stand on the sign.
- **A letter the font lacks** comes from another font Kiln has. If none has it, an open box stands there and the rest of the text
  is as it should be.
- **The server decides.** Letters and lines are counted there. Whether the player may write, is near enough (`Range`, 10 m) and
  the sign is still the same one is asked when the window opens and again when they confirm. A refusal shows in the window, so
  nothing typed is lost. A player may submit four times a second. When two players edit the same place, the last accepted
  text wins. Both see the change on the sign. There is no separate overwrite alert.
- **Builders** uses `Bases.MayBuild` on the server. Inside a base this checks the group's EditBase right and any membership
  a mod keeps for that base. Outside bases this check allows everyone. Use `MayWrite` for a different rule.
- Edit with a keyboard or the controller letter board. The letter board has no buttons for tags; they can be typed on it. Kiln counts Unicode code points after composition. A base letter
  can carry up to eight combining marks. Extra line breaks turn into spaces.
- Arabic, Hebrew, Hindi and other scripts that join or run from right to left show letter by letter from left to right, as in
  Kiln's windows. Kiln has no shaping for them yet.

## The world and the save

| What happens | The text |
|---|---|
| The server restarts | is there |
| The sign is taken down | goes with it. An undo brings back both |
| Another mod or Kiln moves the sign | stays on it |
| A blueprint of Kiln (`Schematic`) copies the sign | is on the copy, if `PlacedTextChangingEvent` allows it. `.kschem` files hold it as `values`; an older Kiln reads past it |
| `PlacedTexts.CopyTo(from, to)` | is on both |
| A container with texts is upgraded into another | goes along, for places with the same name |
| Your mod is unloaded, reloaded or away for a while | is off the screens and stays in the save. With the mod back it is there again |
| An update renames or removes a place | is not shown and stays in the save |
| An update makes `MaxLetters` smaller | shows its beginning; all of it stays in the save |

## What players see

| Player | Sees | Types |
|---|---|---|
| Kiln 1.0, with or without your mod | the text (your model needs your mod, as always) | yes |
| Kiln before 1.0 | the bare wood | no; a line in the chat says that it takes Kiln 1.0 |
| without Kiln | the bare wood | no; the same line |
| Kiln 1.0 on a server with an older Kiln | the bare wood; the block needs Kiln 1.0 on the server | no |

`PlacedTexts.Available`, or the capability `blocks.placed_texts`, says whether it works here and why not.

## What it costs

- Without a block or saved text, Kiln registers the optional channel and save reader but runs no sign tick or drawing.
- **On the server** Kiln looks at up to 64 signs a step to see whether they still stand there. A text goes out once when it changes,
  and once to each player who joins, in parts of 16 KB. A longer text travels on its own. Each connected Kiln 1.0 game
  receives the whole world's signs, even those too far away to draw. Keep private information off signs.
- **On a player's PC** only texts that are near, face the player and are in view are drawn, at most 512, the nearest first. Kiln
  looks about eight times a second, not each frame. Pictures of texts share sheets of 1024 x 512, equal texts share a picture,
  and what nobody has looked at for ten seconds is given back.

A market of 300 signs in view, counted in Kiln's own test (no graphics card, so no frame times yet):

| 300 signs | Pictures | Of Kiln's 960 images | Memory on the card |
|---|---|---|---|
| all different | 300 | 9 | 25 MB |
| all with the same text | 3 (near, middle, far) | 1 | 2.8 MB |
| all different, the player turned away for a while | 6 | 1 | 2.8 MB |

In the dark each sign that can be read at night has a second picture, so 300 different ones have 600, still inside Kiln's own share of
the images (24 at most). `NightBrightness = 0` saves them. Standing still, nothing is made or sent to the card again. One more small image (128 x 72) reads the light for all of them.

`PlacedTexts.Drawn` gives the numbers for the player's PC now.

## Testing without the game

The [test kit](unit-tests.md#placed-texts) has signs: `kiln.PlacedTexts.Place(mod, position, places)` puts one into the test's
world and `kiln.PlacedTexts.Type(player, "Smithy")` types on it. Rights, limits and events are Kiln's own code.

## Good to know

- The text is paint on a flat rectangle, drawn after the game's picture. It takes its brightness from the board around it: one
  value for the whole text, about four times a second. It has no shadow lines and no gloss of its own, and the game's fog and
  water between the player and the sign lie on the board but not on the letters. Choose `SeenFrom` so that this does not show.
- A lid or a door leaf that moves does not take the text along: the rectangle stays with the thing's origin.
- A place much wider than its letters (more than about 300 letters in one line) is less sharp close up.
- Kiln warns above 500 letters, 64 m of viewing distance, 100 m of size or offset, 1,000 lines or 1 m of depth bias.
  Check the result on the actual model. Each drawn side must still fit the scene limit of 65,536 m after scaling.
  Large depth bias (up to 1,000 m) can make text show through walls.
