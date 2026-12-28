# Mod configs (`Kiln.Config`, like Forge's `ForgeConfigSpec` + `ModConfig`)

`managed/Kiln.Api/Config*.cs`. Tests are in `managed/tests/Kiln.Api.Tests/ConfigTests.cs` and `mods/tests/api-test`. This page is about a mod's own settings; for Kiln's see [Kiln's own settings](#kilns-own-settings-kilnkilnjson).

## Declaring
```csharp
public sealed class MyConfig
{
    [Comment("How many homes a player may set."), Range(1, 50)]
    public int MaxHomes { get; set; } = 3;

    public Difficulty Mode { get; set; } = Difficulty.Normal;    // enums are written by name
    [Range(1, 3600)] public TimeSpan Cooldown { get; set; } = TimeSpan.FromSeconds(30);   // "30s", "5m", "1h30m"
    [RequiresRestart] public int Port { get; set; } = 8080;     // a live edit waits for the next mod load
    public List<string> Banned { get; set; } = ["griefer"];
    public PvpSection Pvp { get; set; } = new();                // a nested class = a section
}

[Comment("PvP rules.")]
public sealed class PvpSection
{
    public bool Enabled { get; set; }
    [Range(0, 10), Synced] public double DamageFactor { get; set; } = 1.0;   // [Synced]: sent to Kiln clients, see docs/kiln/sync.md
    [Range(0, 1, 0.05)] public double Chance { get; set; } = 0.25;          // slider in steps of 0.05 (0, 0.05, 0.1 ...)
    [Range(0, 1, 0.1, SoftMax = true)] public double CostMultiplier { get; set; } = 1;   // slider 0..1, a typed 2 or 3 is kept
}

// OnLoad:
_cfg = Config.Register<MyConfig>();                 // ConfigKind.Common -> <configDir>/<modid>.json
_cfg.Changed += e => Log.Info($"changed: {string.Join(", ", e.Changed)}");
var homes = _cfg.Value.MaxHomes;                    // always the current value (updated in place)
```
- Kinds: `Common` → `<configDir>/<modid>.json`, `Server` → `<modid>-server.json`, `Client` → `<modid>-client.json`;
  `Register<T>(kind, name)` for more files (`<modid>-<name>.json`).
- `<configDir>` is `kiln/config`, or the active profile's `configDir` ([profiles.md](profiles.md); the full paths for
  players: [files.md](files.md)); `Config.Directory` tells which. Never build the path yourself (and never derive other
  folders from it).
- Types: bool, whole numbers, float/double/decimal, string, enums, `TimeSpan`, lists/arrays of those, nested classes.
  Attributes: `[Comment]`, `[Range]` (also DataAnnotations' `RangeAttribute`), `[RequiresRestart]`, `[Synced]`,
  `[Personal]` (below), `[ConfigKey("name")]`, `[ConfigIgnore]`. Keys are camelCase member names.
- A server owner can lock any entry of any config, client configs included, so joined Kiln players use the server's
  value while connected ([server-locked-settings.md](server-locked-settings.md)). `[Synced]` is what goes out when the
  owner sets nothing.
- `[Range(min, max, step)]` (mod API 0.2.17) gives the slider of the in-game config page and the launcher a step:
  it moves from `min` in steps of `step` (`min + n * step`, the last one at or below `max`; `[Range(-0.35, 1.05, 0.1)]`
  gives -0.35, -0.25 ... 0.95). It is editor metadata only: a value typed into the number field, read from the file,
  set with `TrySet` or sent by a server keeps the plain bounds check and is never rounded to the step, and a saved
  value off the step stays as it is until the slider is moved. A command argument's `[Range]` ignores the step.
  `ConfigEntry.Step` and the schemas' `step` carry it only when it suits the entry: an int or float entry (not a list
  or duration), a positive finite step no larger than `max - min` that changes a value of the range, and for whole
  numbers a whole step and a whole `min`. Any other step is ignored and the slider moves as with `[Range(min, max)]`.
  The step is the third argument only: `Step = 0.1` as a named argument does not compile (`Step` is a `double?`,
  which C# does not allow in an attribute's named arguments), so write `[Range(0, 1, 0.1, SoftMax = true)]`.
- `SoftMin = true` / `SoftMax = true` (mod API 0.2.26, kiln#155) make a side of the range soft: the slider of the
  in-game config page and the launcher still stops there, but a value past it, typed into the number field, read from
  the file, set with `TrySet` or sent by a server, is kept as it is: no refusal, no clamp, no warning, and the file is
  not corrected. Only the number's own type still bounds it (an `int` entry stays an int, a `byte` 0..255, a `decimal`
  about ±7.9e28). The other
  side stays hard: `[Range(0, 1, 0.1, SoftMax = true)]` refuses a typed -1 (`"costMultiplier" must be in 0..max (got
  -1)`; the soft side shows the type's bound, `max` for a double) and clamps -1 in the file with the usual warning.
  The slider is given the real value and puts its grab at its end; dragging it gives a value of `min..max` again.
  `ConfigEntry.SoftMin` / `SoftMax` and the schemas' `softMin` / `softMax` (written only when true) carry it; the
  file's meta line reads `Range: 0 .. 1 (slider; higher values allowed)`. Durations and lists of numbers follow the
  same rule (their meta line names no slider: `Range: 1s .. 1m (higher values allowed)`), a command argument has no
  bound on a soft side, and a UI block's `set` action or slider may go past it ([ui-blocks.md](modding/ui-blocks.md)).
  DataAnnotations' `RangeAttribute` has no soft sides.
  A mod that sets them needs mod API 0.2.26 (the SDK writes it; an older Kiln refuses the mod at load instead of
  failing on the attribute). An older launcher ignores the flags and keeps enforcing that side. A joined client whose
  copy of the mod still has that side hard keeps its own value for a `[Synced]` entry the server holds past it (the
  server's value is in `ConfigSyncedEvent.Errors`, docs/kiln/sync.md).

## Swatches, item slots and units (Kiln's settings form)
Since 0.2.0-dev.32.2 (mod API 0.2.35) three tags let Kiln's in-game Settings form show a setting as what it means
instead of a drop-down of names or a bare number. They are display only: the file, its comments, the schema snapshot and
every value stay exactly as without them (an enum is still written by its name).

```csharp
public enum CompassColour { [Swatch("#F5C558")] Gold, [Swatch("#93CDDB")] Frost, [Swatch("#BE9CDB")] Heather }

public enum Offering
{
    [ItemIcon("Material_T1_Flame_Essence_Spark")] Spark,
    [ItemIcon("Material_T1_Resin")] Resin,
    [ItemIcon("0x6f0139e1")] Amber,             // an item id works too
}

public sealed class AltarSettings
{
    [Comment("The colour of your altar marker on the compass.")]
    public CompassColour CompassColour { get; set; } = CompassColour.Gold;     // a row of colour swatches

    [Comment("The offering the altar ledger tracks.")]
    public Offering TrackedOffering { get; set; } = Offering.Spark;            // a row of item slots

    [Range(40, 240, 10, Unit = "m")]
    public int TrackingRadius { get; set; } = 160;                             // the slider reads "180 m"
}
```
- `[Swatch("#RRGGBB")]` on every option of an enum: the setting is a row of colour swatches, the chosen option's name
  written under the setting's name. `[ItemIcon("debug name or id")]` on every option: a row of the game's item slots
  with each item's icon (tinted by its rarity when Kiln knows it), each option named by its item in the player's
  language. The item is its debug name in any case (`"Material_T1_Resin"`, or the `Kiln.GameIds` constant
  `GameItems.Material_T1_Resin`) or its id (`"0xf4f57bb1"`); a display name ("Resin") is not an item here. An item a mod
  adds is known by its debug name only where the world's item list is loaded (the host's world, a server), not in the
  main menu or on a client that joined another's world: name such an item by its id (known wherever Kiln knows the
  item's name).
- Only a fully tagged enum gets the tiles: a mix, an untagged option, a colour that is not `#RRGGBB` or an item Kiln does
  not know keeps the drop-down, and a warning in the log names the mod, the entry and the option. Nothing is thrown into
  your load. The tiles take at most the drop-down's width and wrap to a second line; more than two lines of them (about
  18 swatches or 14 item slots at 1080p) is a drop-down again. Left / Right move between tiles, Enter or A picks one; one
  pick is one Undo step (picks of the same setting less than a second apart are one, as with the drop-down); a
  server-locked setting shows its tiles disabled. Kiln's side panel lists the options with the
  same swatches or icons.
- `Unit = "m"` on `[Range]` of an int or float entry: the slider, the value, the default, the range and the step show it
  after the number with a no-break space ("180 m"); `"%"` and `"°"` follow the number directly ("85%"). At most 12
  characters; a longer one is ignored with a warning.
- Code that reads `ConfigEntry` sees the unit as `ConfigEntry.Unit` (trimmed; null when there is none or it was not
  valid). The option tags are not on `ConfigEntry`: a mod drawing its own settings reads its enum's attributes itself.
  The old config page (`Ui.AddConfigPage` screens) and the launcher's offline editor ignore them.
- They are `[Experimental("KILNX033")]` with the rest of the in-game UI rebuild: opt in with
  `<NoWarn>$(NoWarn);KILNX033</NoWarn>` ([analyzers.md](modding/analyzers.md#kilnx033)). A mod built with them needs mod
  API 0.2.35 or later. The 0.2.0-dev.32.9 SDK writes its own mod API, 0.2.37, into `kiln.mod.json` as `apiVersion` by
  default: an older Kiln then refuses the mod at load ("needs Kiln API 0.2.37"). A mod that sets a lower `KilnApiVersion`
  to run on older Kilns too must leave `Unit` out: an older Kiln cannot read a `[Range]` that sets it, so `Config.Register` throws
  there and the mod fails to load. `[Swatch]` and `[ItemIcon]` are only ignored there (a drop-down). Without the tags
  nothing changes for your mod.

## Settings that hold items (`[ItemPicker]`)
Since 0.2.0-dev.33.42 a setting that holds one of the game's items, or a list of them, can be picked in Kiln's Settings form
instead of typed as a debug name:

```csharp
public sealed class LootSettings
{
    [Comment("Never picked up."), ItemPicker]
    public List<string> Skip { get; set; } = ["Material_T1_Twigs"];

    [Comment("The bait the trap uses."), ItemPicker("Materials", "Consumables")]
    public uint Bait { get; set; }                          // 0: none
}
```
- It goes on a `string` or `uint` entry (one item) or a list or array of them (any number). A text holds the item's debug
  name (an item a mod adds, or one newer than Kiln's list: its id, `"0x5b9329b8"`), a number its id (`ItemId.Value`).
  On an entry of another type, or a `uint` with a `[Range]`, it is ignored and a warning in the log names the entry.
- The setting's row shows the chosen items' icons and a button with how many there are (one item: its name). The button
  opens a page in the form. A list opens on **what is chosen**, not on every item of the game; a search looks through every
  item by its name in the player's language, its English name, its debug name or its id, and a drop-down lists one
  category at a time, so a controller never has to type. Items that share a name (the game has many a weapon once per
  level) show their debug name under it. A press adds or removes an item of a list; for one item it is the
  choice and the form comes back. Each press applies at once and can be undone, **Remove all** empties a list, and Esc / B
  goes back to the setting. The side panel goes on explaining the setting and names its items.
- `[ItemPicker("Materials")]` offers only the items of the named categories (the names of `ItemCategory`, in any case). A name
  that is none is left out with a warning in the log. It narrows what the player is shown; it checks nothing.
- One item can be set back to none (an empty text, 0) when that is the entry's default.
- A text no item has (a mod that is not installed, a typing error in the file) stays in the list, marked "Not in this game",
  until the player removes it. Your mod still has to expect one.
- It is display only: the file, its comments, the schema snapshot and every value are as without it. The launcher's editor
  shows the entry as it does any text, number or list. A mod built with it needs mod API 0.2.82 (0.2.0-dev.33.42) or later.

A page you draw yourself has [`UiItemPicker`](modding/ui-kit.md) for choosing one item.

## Settings that need another one (`[ShowWhen]`)
Since 0.2.0-dev.33.42 the Settings form can hide a setting or a whole section until the player picks an option.

```csharp
public enum FountainMotion { Still, Fountain, Cascade }

public sealed class FountainSettings
{
    public FountainMotion Motion { get; set; } = FountainMotion.Still;

    [ShowWhen(nameof(Motion), FountainMotion.Fountain, FountainMotion.Cascade)]
    public float Height { get; set; } = 3;   // Hidden while Motion is Still

    public bool OwnLook { get; set; }

    [ShowWhen(nameof(OwnLook))] public string Look { get; set; } = "";
    [ShowWhen(nameof(OwnLook), Greyed = true)] public int Seed { get; set; } = 1;
}

public sealed class WaterSettings
{
    public bool Fountains { get; set; } = true;
    [ShowWhen(nameof(Fountains))] public FountainSettings Garden { get; set; } = new();   // everything in the section
    [Collapsed] public FountainSettings Harbour { get; set; } = new();                     // starts closed
}
```
- **Which setting:** a member of the same class, by its C# name (`nameof`): a bool, an enum, a number, a text or a duration (its
  value written as text, `"5m"`). A class used for several sections works in each of them.
- **Which values** match? Any one of those listed. With no values, a switch must be on. Values are compared as the
  other setting's type, so `3` fits a `float`. Use named enum values.
- **Where it shows:** right under the setting it needs, a little indented, also when the class declares it elsewhere. That setting
  gets a small arrow before its name: down while something shows under it, right while nothing does. Picking the option opens and
  closes it; the pointer can turn the arrow too, to put those rows away and get them back, until the setting changes. While
  the picked option uses none of them, the arrow is only a hint that others do. Errors, pending restarts, `Greyed = true` rows
  and the row a search or a jump goes to always show. A section with `[ShowWhen]` keeps its caption and its place. Only the page's order changes, never the file's.
- **It chains:** a setting that needs one that is not used itself is not used either.
- **`Greyed = true`** keeps the setting visible while it is unused. The player can read its value and what it needs
  ("Only with Own look: On"), but cannot edit it there. A search also shows hidden matches this way, for example
  "Only with Motion: Fountain / Cascade". A hidden row with an error stays visible with the error until it clears.
- **Reset to defaults** and **Undo** cover hidden and greyed settings too.
- It follows the value the player sees, while they still drag a slider too.
- **Display only.** The file, its comments, the saved value, what your mod reads, the sync, the locks and the checks are the same as
  without it, so your mod still decides what the value does.
- A tag that is wrong (no such member, the setting itself, a list or a section, a value the other setting cannot have, settings
  that need each other in a circle) is ignored with one warning in the mod's log; the setting shows as without it.
- `ConfigEntry.ShowWhen` lists an entry's conditions, those of the sections around it first, and `ConfigFile.IsUsed(path)` says
  whether they hold now: for a page you draw yourself.

## Sections that open and close (`[Collapsed]`)
Since 0.2.0-dev.33.42 the caption of each section in the Settings form opens and closes it, with the pointer, the keys and the controller, when the
form has more than one section. Every section starts open. `[Collapsed]` on a section member or on the section's class makes it start
closed; it counts for the sections inside it too.
- What the player opened and closed stays that way until the game closes. It is not saved.
- A closed section flags errors and changes that need a restart. Its modified mark counts only settings visible when it opens.
  A section with no visible settings has no caption.
- A search opens the sections it finds something in while it runs, and going to a setting opens its section.
- The launcher's config editor and Kilnwarden's do the same, with both attributes. A launcher or a Kiln older than 0.2.0-dev.33.42 ignores what
  the schemas say of them: every setting shows as always.

## Settings in the player's language
Since 0.2.0-dev.33.42 the Settings form shows a mod's settings in the language of Kiln's menu when the mod's
[locale files](modding/lifecycle.md#mod-texts-locales) have texts for them. The class and its `Config.Register` stay as they are:

```json
// locales/de.json
{ "config": {
    "enabled": { "name": "Automatisch aufheben", "description": "Hebt auf, was in deiner Nähe liegt." },
    "mode": { "name": "Verhalten", "options": { "TakeAll": "Alles nehmen", "LeaveRest": "Rest liegen lassen" } },
    "limits": {
      "name": "Grenzen",
      "yourLimit": { "name": "Deine Grenze", "description": "So viele von jedem Gegenstand behältst du." } } } }
```

| Key | What it is | Without it |
|---|---|---|
| `config.<path>.name` | a setting's name (`limits.yourLimit`: the path as in the config file, same case) | the key in words ("Your limit") |
| `config.<path>.description` | what it does | its `[Comment]` |
| `config.<path>.options.<Option>` | an enum's option, by its name in the code | the name in words ("Take all") |
| `config.<section>.name` | the caption over a section's settings | the section's key in words |
| `config.<section>.description` | the line beside the caption in the launcher (since 0.2.0-dev.33.43; the game shows the caption alone) | the section's `[Comment]` |
| `config.*.<setting>.name`, `.description`, `.options.<Option>` | the same setting in every section | its own text above, then as there |
| `config.<file>/name` | the caption of one config of a mod that has several | the file's name in words |

- **Which text:** the language of Kiln's menu (`KilnLanguage.Current`), then its main variety, then English, as for `Mod.Text`; then
  the last column. A text left blank counts as missing. Every text is optional, so a half-done translation still works. While the
  overlay cannot draw a language yet (`KilnLanguage.OverlayInEnglish`) the settings are English, as the rest of the menu.
- **English too:** `en.json` is optional for `config.*` keys: English already falls back to the code's words and `[Comment]`,
  and `kiln lint` ([KL212](modding/lint.md#kl212-locale-key)) does not warn on `config.*` keys absent from `en.json`. Put them in
  `en.json` as well when you want translators to see every setting key and have `kiln lint` flag missing translations, or to name
  a setting better than its key does.
- **Several configs:** `config.<path>` counts for each config of the mod that has the path. Where two share a path and mean
  different things, put the file before it: `config.server/enabled.name`, `config.menus-client/enabled.name` (the file's name in
  `kiln/config` without the mod's id and `.json`). In each language that one is asked first.
- **The same setting in several sections:** `*` stands for the section (its whole path, one part or more), so a class used for five
  sections needs its texts once: `"*.enabled": { "name": "Eingeschaltet" }` under `config`. With a file before it:
  `config.server/*.enabled.name`. It never names a setting outside every section. In one language the setting's own text comes
  first, and one for the file before one for any file: `server/red.enabled`, `red.enabled`, `server/*.enabled`, `*.enabled`. Only
  then the next language is asked, so a German text with a star comes before an English one without. In nested sections the
  longer end wins: `*.colour.tint` before `*.tint`.
- A setting called `name` inside a section that has a caption: write its keys with dots
  (`"config.shop.name.name": "Name of the shop"`), because in the nested form the caption has that place.
- An option with an `[ItemIcon]` item keeps the item's name in the player's language.
- The form's search finds a setting by the words the player sees and, as before, by its key in the file.
- **Unmatched keys:** if a `config.*` key in `locales/` matches no registered setting of the mod (a typo in the path, case, config
  file prefix or option name), Kiln logs one info line in the mod's log naming it. Before the mod runs, `kiln lint` gives a hint
  for a name, description or option whose setting its code never names ([KL212](modding/lint.md#kl212-locale-key)).
- **The launcher:** its Configs window shows the same texts, in the launcher's language, for the mod the profile lists or the
  one in the game's or server's `kiln/mods` (`config_texts`), and names a config by its `config.<file>/name` in the file list.
  A server's web admin pages keep the code's words.
- Display only: the config file and its comments, the schema snapshot, the old config page and a mod's own
  `Ui.AddConfigPage` screens stay as the code has them. An older Kiln ignores the texts, so no newer mod API is needed.

## Hints for server admins (`[Personal]`)
Since 0.2.0-dev.32.37 (mod API 0.2.56) `[Personal("why")]` on an entry, a section or the config class says the setting
is the player's own choice, such as one that only changes what that player sees:

```csharp
public sealed class LookSettings
{
    [Personal("only changes what you see")] public bool ShowSightRays { get; set; }
    [Range(1, 50)] public float Radius { get; set; } = 15f;      // no hint: an ordinary setting
}

[Personal] public sealed class HudSection { public int Scale { get; set; } = 100; }   // every entry in it, no reason given
```
- It is a hint only. The launcher's and Kilnwarden's locked-settings pickers show it beside the entry ("The mod's author:
  the player's own choice", and the reason); a server owner who locks the entry, or all settings, still sends it. A
  client config (`ConfigKind.Client`) is shown as "each player's own" without any attribute.
- The innermost one counts: an entry's own reason over its section's, a section's over the class's.
- `ConfigEntry.Personal` carries it: null without one, "" without a reason, else the reason. The live schema
  (`ConfigFile.Schema()`) and the snapshot (`personal` on entries and sections) carry it too. The file's comments do not
  change.
- A mod built with it needs mod API 0.2.56: an older Kiln refuses the mod at load.

## Settings the server reads for each player (`ServerReads`)
Since 0.2.0-dev.33.28. Some things a server's mod does for a player depend on that player's own choice, such as how much
a riding camera the server moves should move. Mark the entry, and the server can ask what each player has:

```csharp
public enum CameraMotion { Full, Calm, Off }

public sealed class RidingSettings
{
    [Personal("how much the riding camera moves", ServerReads = true)]
    public CameraMotion FlightCamera { get; set; } = CameraMotion.Full;
}

public sealed class RidingMod : Mod
{
    private ModConfig<RidingSettings> _riding = null!;

    public override void OnLoad()
    {
        _riding = Config.Register<RidingSettings>(ConfigKind.Common, "riding");
        Events.On<PlayerSettingChangedEvent>(e =>
        {
            if (e.Config == _riding) Apply(e.Player);   // the server's tick thread
        });
    }

    private void Apply(EntityId rider)
    {
        var motion = _riding.PlayerValue<CameraMotion>(rider, "flightCamera");
        Log.Info($"{rider} rides with camera motion {motion}");
    }
}
```
- **What a player types is sent as it is.** A marked text entry carries the player's own words to every server that has the
  mod, so mark single entries rather than a whole class, and leave out what is nobody's business. The settings in the game
  say it under a marked entry's description: "The server you play on can read this setting."
- **It is the player's word.** Their game sends it, so a changed game can send anything the entry allows. Use it for the
  player's comfort, never for a rule: a limit belongs in an entry the server locks or `[Synced]`.
- **What leaves the player's PC:** the running values of the entries marked this way, of mods the server also has, sent
  when they join a server and when they change. Nothing else of any config goes to a server, and without the mark nothing
  does. The player's `kiln.log` names the entries that were sent, not their values.
- `PlayerValue(player, "path")` answers what that player's game runs. It is the **declared default** when their game sent
  nothing: no Kiln there or an older one, the mod not installed there, or the message has not arrived yet. The server's
  own file value is never used as a player's. `PlayerValueSource` says which it is (`Player`, `Default` or `Locked`).
- **A locked value wins:** when `locked-settings.json` locks the entry, or it is `[Synced]`, the answer is the server's
  value, which the player's game runs too.
- `PlayerSettingChangedEvent` says a player's answer changed: their value arrived or changed, or an admin locked or
  unlocked it. It is not raised when a value first arrives and is the default, nor again for a mod that is reloaded: ask
  `PlayerValue` where you need the value, and use the event to follow it.
- Register the config on the server as well (`ConfigKind.Common`): the server checks each value against its own entry,
  and one it refuses (another mod version) reads as the default.
- Like the reason, the mark follows the innermost `[Personal]`: an entry with a plain `[Personal]` inside a section or
  class marked `ServerReads` is not sent.
- On a host, the host's own character answers with the running value.
- One player's game sends at most 128 configs and 131072 characters of marked values.
- `ConfigEntry.ServerReads` and the schemas' `serverReads` show which entries are marked.

## Setting previews (`[PreviewImage]`)
Settings and enum choices can declare an optional local PNG (or animated PNG sprite sheet) shown under the description in
Kiln's Settings inspector (**Setting details**). Previews are display only: they are never written into the JSONC config
file, its comments or the offline schema snapshot.

```csharp
public enum BorderStyle
{
    [PreviewImage("previews/border-solid.png")] Solid,
    [PreviewImage("previews/border-dotted.png")] Dotted,
    None,                                               // inherits the setting's preview, or shows none
}

public sealed class MapPreviewSettings
{
    [Comment("Show region names on the world map.")]
    [PreviewImage("previews/region-names.png")]
    public bool RegionNames { get; set; } = true;       // static PNG

    [Comment("Animate stacked map pins expanding.")]
    [PreviewImage("previews/stacked-pins.png", 480, 270, 24, 12)]
    public bool StackedPins { get; set; } = true;       // 2880x1080 sheet: 6x4 grid of 480x270 frames, 24 frames @ 12 fps

    [Comment("How region borders are drawn on the map.")]
    [PreviewImage("previews/border-default.png")]       // fallback when an option has no [PreviewImage]
    public BorderStyle BorderStyle { get; set; } = BorderStyle.Solid;
}
```

- **Paths and limits.** Paths are relative to the declaring mod's content folder (works for folder mods and `.kiln`
  packages), use `/`, end in `.png`, and reject leading separators, drive prefixes and `..` traversal. Images may be up
  to `4096×4096` px and `32 MiB`.
- **Choice browsing and fallback.** Opening a choice drop-down and hovering or moving keyboard/controller focus across
  choices updates the preview immediately without saving or changing the value; cancelling returns to the current value.
  Swatch and item-slot pickers do the same while hovering or focusing a tile. An option without `[PreviewImage]` falls
  back to the setting's own `[PreviewImage]` when present, or shows no preview (never the previously hovered option).
- **Sprite-sheet rules.** Frames are indexed row-major (left-to-right, top-to-bottom) starting at `(0, 0)`. Frame width
  and height are in pixels (`1..4096`), `frameCount` is positive, and `framesPerSecond` is finite and positive. The image
  must provide enough cells (`floor(imageWidth / frameWidth) * floor(imageHeight / frameHeight) >= frameCount`); unused
  trailing cells after `frameCount` on an incomplete final row are skipped when looping back to frame `0`.
- **Motion and visibility.** Animations advance only while the preview is visible in the inspector and pause when scrolled
  out of view or closed. With **Reduced motion** on, animated previews immediately hold on frame `0`.
- **Diagnostics and safety.** Files are read off the render thread, cached in a small LRU per session, and released when
  Settings closes, switches mods, or the mod unloads/reloads. Invalid metadata, missing/corrupt/oversized files, or
  mismatched sheet bounds log one warning in the mod's log and leave the normal inspector layout unchanged.
- **API.** Code inspecting config metadata reads `ConfigEntry.Preview` (`ConfigPreview?`) and
  `ConfigEntry.PreviewFor(option)`. `[PreviewImage]`, `ConfigPreview`, `ConfigEntry.Preview` and `ConfigEntry.PreviewFor`
  are `[Experimental("KILNX033")]` ([analyzers.md](modding/analyzers.md#kilnx033)).

## The file
Commented JSONC, written from the schema: each entry has its comment and a meta line (`Default`, `Range`, options,
"Requires a restart", "Synced to clients"). On every load Kiln keeps the user's values, clamps out-of-range numbers
(warning in kiln.log, file corrected; a value past a soft side is in range), replaces unusable values with the default (warning), adds missing entries,
keeps unknown keys (marked "Unknown key"), and rewrites the file in canonical form only when that changes it. A file
that is not valid JSON is left alone and the previous values stay (`LastError`). Restoring the last accepted text
or saving successfully clears the read error. `LastWriteError` reports write failures separately.

**An admin's own comments** (`//` and `/* */`) stay at the key they stand at, on every load and every write; Kiln's own are
written anew.
- Comments inside a list stay there until the list changes. Then they move above its key.
- The comments of a key the mod renamed stay with the old key, which is kept as unknown.
- Kiln knows its own earlier wording from the schema snapshot of the last start (below). A line it cannot tell from an
  admin's is kept.
- Kiln checks that the file with the comments holds the same keys and values as without them. If not, it writes the file
  without them and logs one warning.
- One of Kiln's own entries whose default changed (`allowCharacterFlight` in `rules.json`, 0.2.0-dev.33.27) takes the new
  default once, if it still stands as the older Kiln wrote it. One with a comment of an admin's is never changed.
- A comment between a key and its colon makes the file invalid JSON for Kiln, as before.

## Offline schema snapshots
`Config.Register` also writes `<configDir>/.schema/<id>.json`: the config's schema without values (format
`schema/config-schema.schema.json`, contracts.md 5.5), so the launcher can edit the file while the game is not
running. It holds `format`, `source: "kiln"`, `file` (`<id>.json`), `valueFormat: "jsonc"`, `id`, `mod`,
`modVersion`, `kind`, `kiln`, `sections[]` (path, comment, synced, personal, collapsed, showWhen), `entries[]` (path, type, comment, default,
requiresRestart, synced, min, max, step, softMin, softMax, options, personal, serverReads, showWhen), `written` and `schemaHash` (sha256 of the rest). Written atomically, and only when the schema changed:
a reload of the same mod version with the same class keeps the file; a changed class or mod version rewrites it.
`showWhen` gives the other setting's full `path` and its allowed `values` as written in the file. Only `Greyed = true`
adds `greyed: true`. An entry carries its own `showWhen` when set. Conditions on enclosing sections also apply.
A section that starts closed has `collapsed: true`.
`ConfigFile.SchemaSnapshot()` / `SnapshotPath` give the same in code.

## Reloading edits
Kiln watches the config folder and the open world's config folder. A worker checks modification times and sizes
every five seconds (every second if the global watcher could not start). A watcher notification brings the check
forward. If both values match, the worker compares the affected file with the last text Kiln read or wrote,
including an edit it refused. Without a notification, the fallback poll can miss an edit that preserves both
values. Call `ConfigFile.Reload()` on the tick thread to read the file explicitly.

The service tick applies detected changes. Kiln calls `ConfigFile.Changed` in the context of the mod that added
the handler and posts `ConfigChangedEvent` on the bus. `Changed` lists the updated running values and `Source`
identifies the cause, such as `File` for an edit or `Api` for `Set`. Entries marked `[RequiresRestart]` keep their running
value until the mod reloads. The event's `PendingRestart` lists newly changed settings that need a restart.
Restoring the same saved value after a rejected edit does not repeat that notification.

## In `Mod.OnBoot`
A boot mod (`"boot"` in kiln.mod.json, `KilnBoot` in the SDK) can read its settings in `OnBoot`, before the game's first tick,
and stage boot content with them:
```csharp
public override void OnBoot(BootContext boot)
{
    var altars = Config.Register<Settings>().Value.Altars;   // the file's value, else the default
    BootDefinitions.For(boot).Define("altars", new StatusBlock { Name = "Altars", Seconds = altars });
}
```
- `Register` reads the file and its defaults as in `OnLoad` (values validated and clamped, the same warnings) and `Value`
  holds them. Nothing is written in `OnBoot`: a missing file, the canonical form and the schema snapshot are written when the
  mod's runtime instance registers the same config (in its `OnLoad`).
- That runtime registration takes over what `OnBoot` read: the same text, not read again while the file is unchanged, so
  `OnBoot` and the running mod see the same values. A file edited in between is read again and kiln.log says so ("changed after
  the mod's OnBoot read it"); `OnBoot` used the earlier values.
- The boot content was made with these values: they are frozen with the mod's files. A later load of the mod in the same
  process (after an unload) whose config file now gives other values is refused with `RestartRequiredBoot`, naming the
  changed entries; the same values written another way (Kiln's canonical rewrite included) load
  ([modding/onboot.md](modding/onboot.md#after-a-change-restart)).
- `OnBoot` runs on an instance of the mod that is unloaded when it returns, so `Register` again in `OnLoad`: the object from
  `OnBoot` is not the one the running mod keeps. The config is in `Config.All` from that registration on.
- A callback your `OnBoot` leaves behind (a `CancellationToken`'s, say) can run later, inside another mod's `OnBoot` or on the
  tick. `Register` there gives your mod's values, but Kiln keeps nothing: not for your boot content, not for your running
  mod, and the config is not in `Config.All`. kiln.log says so in a line that starts with `boot: <your mod id>: config`.
  `RegisterWorld` there throws. Read the config in `OnBoot` itself, or in `OnLoad`.
- Refused in `OnBoot`, with "… is not available in OnBoot (it runs before the game's first tick); call it in OnLoad":
  `Set`/`TrySet`, `Save`, `Reload`, adding a `Changed` handler, and `RegisterWorld` (no world exists yet). The same message
  comes from every other tick-thread member called there.
- The build says the same: [KILN035](modding/analyzers.md#kiln035) reports those members in `OnBoot`, and leaves
  `Config.Register` and reading `Value` alone.

## Per world
`Config.RegisterWorld<T>()` (or `Mod.WorldConfig<T>()`) keeps one file of the config for each world, in the world's folder beside
`WorldData`, and the values follow the world that is open: [modding/lifecycle.md](modding/lifecycle.md#per-world-config-worldconfigt).
The file is a server-kind config (`<modid>-world`); `ConfigFile.PerWorld`, `WorldId`; `ConfigChangeSource.World` when another world replaces the values.
Beside it, `schema/<modid>-world.json` holds the schema Kiln last wrote the file from (the format of the offline snapshots). Only
Kiln reads it, to tell its own earlier comments from an admin's after a mod update; it can be deleted.

## Registry (for the dashboard / an in-game menu)
- `Config.All`, `Config.Find(id)`, `Config.Schema()` (JSON array), `Config.Directory`.
- `ConfigFile`: `Id`, `ModId`, `Kind`, `FilePath`, `Entries` (path, type, comment, default, value, file value, min,
  max, options, requiresRestart, synced, fromServer, personal, showWhen), `Get(path)`, `IsUsed(path)`, `TrySet(path, value, out error)` / `Set` (validates, refuses
  out-of-range, writes the file, raises the change; values may be CLR values, `JsonElement`/`JsonNode` or text such as
  "12", "on", "Hard", "5m", "[1, 2]"), `Save()` (after changing `Value` in code), `Reload()`, `Schema()`/`SchemaJson()`,
  `ValuesJson()`, `SyncedValuesJson()`, `PendingRestart`, `Warnings`, `LastError`, `LastWriteError`, `LoadedAt`.
- A file that cannot be written (a read-only folder, a full disk) is never reported as saved. `TrySet` is all or
  nothing: it returns false with "cannot write" and the reason in `error`, the entry keeps its running value and its
  file value, and no change is raised. `Set` and `Save` do not throw for it, as before 0.2.0-dev.28: the value applies
  for this session and the failure is logged. `LastWriteError` (since 0.2.0-dev.28) says why the last write failed
  and is null after one that succeeded: read it after `Set` or `Save` before you tell a player "saved". A value `Set`
  could not save is written by the next write that succeeds; until then `TrySet` of that same value answers false.
  Reading a config never fails for this: a file Kiln cannot rewrite at registration is only logged.
- Threads: `Register`, `Set`, `Save`, `Reload` on the tick thread (`Register` also in `Mod.OnBoot`, see above); reads anywhere
  (values are plain objects).
- A config belongs to the mod whose code calls `Register` or `RegisterWorld`, even in a callback that .NET runs inside
  another mod's code (a `CancellationToken`'s). Two exceptions belong to the mod that is running: code in an assembly its mod
  lists in `exports`, and a lambda that only returns `Register`'s result (`() => Config.Register<T>()`), where .NET can drop
  the lambda from the call stack. Store the result in a variable first to avoid the second.
- A mod's configs leave the registry when it unloads; the file stays.

## Kiln's own settings (`kiln/kiln.json`)
`<game or server folder>/kiln/kiln.json` says how Kiln itself runs. Every key is optional. The table gives the value
Kiln uses when a key is absent. Kiln reads most keys when the game or server starts.

A `"server"` or `"client"` section overrides top-level keys on that side, for the keys marked "sides" below
([kiln.json per side](client.md#kilnjson-per-side) says more about most keys).

| Key | Default | Values and what it does |
|---|---|---|
| `policy` (sides) | `"ask"` | On an unverified game version, `ask` prompts the player or warns and continues on a dedicated server. `any` continues. To keep Kiln idle, set `verified-only` inside `client` or `server`. At the top level Kiln treats it as `ask`. |
| `clr` (sides) | `true` | `false`: no .NET, so no C# mods or Kiln services |
| `plugins` (sides) | `true` | `false`: no native plugins |
| `log_level` (sides) | `"info"` | `error`, `warn` (or `warning`), `info`, `debug`, `trace` |
| `native.policy` (sides) | `"always"` | `always`, `verified-only`, `never`: whether native mods load ([Native mods](native-mods.md)) |
| `preview` (sides) | `false` | `true`, `"all"` or a list of capability names lifts the client gate for what waits for a game test ([Capabilities](services/caps.md)) |
| `developer_debugging` (sides) | `false` | the debug file and pipe for `kiln debug` ([Debugging](modding/debugging.md)) |
| `mapLayersTrace` (sides) | `false` | extra map drawing lines in `kiln.log` |
| `tasks.workers` (sides) | a quarter of the processor cores, 1 to 4 | 1 to 8 ([Tasks](services/tasks.md)) |
| `tasks.long_running_global` (sides) | `8` | 1 to 16 |
| `tasks.watchdog_running_s`, `tasks.watchdog_queued_s` (sides) | `30` | 5 to 600 seconds |
| `new_build_backup.enabled` (sides) | `true` | the world backup at a new game version, and the copy of a world that misses a mod |
| `new_build_backup.max_mib` (sides) | `4096` | 1 to 1048576: a bigger backup is not made |
| `new_build_backup.keep` (sides) | `3` | 1 to 50 automatic backups of a new game version |
| `unloadAtExit` | `"auto"` | `auto`, `on`, `off`: exit steps when the game closes; `auto` calls native plugins under Wine only ([Native mods](native-mods.md)) |
| `cooked` (sides) | `"warn"` | `warn`, `local`, `any`: a mod's cooked file that no cook of this game made ([Cooking](modding/cooking.md)) |
| `assets.ioRing` | `"auto"` | `auto`, `off`, `on`, `disk`: the game's I/O ring on Windows 11 ([Assets](services/assets.md#the-games-io-ring-020-dev3237)) |
| `riding.playerCarry` (sides) | `true` | players can ride ([Riding](services/ride-seats.md)) |
| `riding.playerFlight` (sides) | `true` | players can fly on creatures |
| `mods.community_libraries` | `true` | mods can use community libraries ([Community libraries](modding/community-libraries.md)) |
| `mods.hosted` | `true` | a game that hosts a world also loads `server` mods |
| `mods.fault_limit`, `mods.fault_window_s` | `5`, `60` | a mod with this many errors within this many seconds is switched off |
| `mods.stop_timeout_ms` | `5000` | how long Kiln waits for a mod to stop (at most 60000) |
| `mods.test_timeout_s` | `30` | the time limit of one mod test |
| `mods.crash_reports` | `true` | Kiln writes a crash report file, for example when it switches a failing mod off |
| `impacts.staminaLifeTime` | `true` | ends the stamina-damage hits of Chain Lightning and Lightning Channel |
| `impacts.orphanCleanup`, `impacts.orphanCleanupAfter` | `false`, `60` | ends hits the game can no longer end, after this many seconds (10 to 3600) |
| `gate.holds` | `true` | `false` switches all gate holds off |
| `gate.frameBudget.reads`, `gate.frameBudget.hard` | `20000`, `false` | reads each owner may make per step; `true` enforces the limit |
| `gate.turnBudgetUs`, `gate.holdBudgetUs` | `1000`, `500` | time budgets in microseconds (server world) |
| `shroudforge.backend` | `"hosted"` | `hosted`, `installed`, `kiln`: what runs ShroudForge mods ([ShroudForge mods](shroudforge-compat.md)) |

**Menus, chat and overlay** (`"ui"`, on the player's PC, top level only). Most of them are in the game under
Settings > Kiln or in the launcher's Settings.

| Key | Default | Values |
|---|---|---|
| `ui.look`, `ui.theme` | `"game"`, `""` | `game`, `translucent`, `kiln`, `theme` ([Looks and themes](ui.md)) |
| `ui.background`, `ui.opacity`, `ui.scale` | `0.55`, `1`, `1` | 0.1 to 1, 0.3 to 1, 0.75 to 1.5 |
| `ui.text_scale` | `1` | `0.8`, `1`, `1.2`, `1.4` |
| `ui.language` | `"auto"` | the game's language, or a tag such as `de-de` |
| `ui.sounds`, `ui.reduced_motion` | `true`, `false` | |
| `ui.glyphs` | `"auto"` | `auto`, `xbox`, `playstation`, `switch` |
| `ui.rumble`, `ui.rumble_strength`, `ui.rumble_quiet_ms` | `false`, `1`, `300` | strength 0 to 2, quiet time at least 50 ms |
| `ui.kilnMenusAndNotices` | `true` | `false` keeps Kiln out of the game's menus |
| `ui.item_icons.max_icons`, `ui.item_icons.max_mib` | `512`, `48` | 64 to 512 icons, 8 to 128 MiB |
| `ui.overlay` | `"auto"` | `auto`, `on`, `off` |
| `ui.subsurface` | `true` | Light under the skin for mods that use it. Change it in Settings > Graphics. Applies at the next start. `KILN_SUBSURFACE=0` or `1` overrides it. |
| `ui.overlayMemoryCheck`, `ui.fogPatch`, `ui.meshGlowPatch`, `ui.backpackScroll` | `true` | |
| `ui.chatHistory` | `false` | Up/Down history in the chat field |
| `ui.chatCompletion`, `ui.chatColors`, `ui.chatRich`, `ui.chatPad`, `ui.chatClicks`, `ui.chatLinks`, `ui.chatLog`, `ui.offlineChat` | `true` | [Chat history and the chat log](chat-history.md) |
| `ui.chatLogLines` | `2000` | 200 to 10000 |
| `ui.outlines` | `"game-first"` | `game-first`, `mods-first`, `off` |
| `ui.imguiErrors` | `"log"` | `log`, `show`, `break` (for mod authors) |
| `ui.ammoTrace` | `false` | a log of which ammunition the game picked |

**Graphics** (`"graphics"`): `fpsCap`, DLSS settings, `readout`, `upscaler` and `amdUpscaler`, with their defaults, are
listed in [Kiln's graphics tools](graphics.md).

Kiln's services keep their settings in other files, mostly in `kiln/config/`: see [Files](files.md) and, on a server,
[Kiln's server settings](dedicated-servers.md#kilns-server-settings-kilnconfig).
