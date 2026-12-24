# Localized entry texts and unread registry fields

Give one game item, perk or buff its own name and description, or identify fields that a particular game build
ignores. See the [service design and evidence](../services/registry-and-world-identities.md).

## One game entry's own name and description

Several game items can share a name. Use the exact `RegistryId` overload in the GameStart Alter or Final pass to
change just one of them. This example also reads the status of a fuel field. The status read is independent of the rename.

```csharp
using Kiln;
using Kiln.Registry;
using DataRegistry = Kiln.Registry.Registries;

public sealed class TkGameTextMod : Mod
{
    public static string FuelStatus() => Capabilities.Get("registry.items.fuel.burnTime").Reason.DisplayName();

    public override void OnRegistry(RegistryContext context)
    {
        var registry = DataRegistry.For(context);
        registry.Alter(stage => stage.Items.SetTexts(RegistryId.Game("ammo_t1_spell_ice_bolt_lvl5"),
            new RegistryTexts { Name = new() { ["en"] = "Frost Lance", ["de"] = "Frostlanze" } }));
    }
}
```

- **Selection.** To edit a stock perk or buff, pass its exact game ID to `stage.Perks.SetTexts(perkId, texts)`
  or `stage.Buffs.SetTexts(buffId, texts)`. Use a `RegistryTexts` with `Name`, `Description` or both. The string
  overload accepts patterns for registry additions and refuses stock entries.
  A data pack can opt in with `{"registry":"items","select":"game:ammo_t1_spell_ice_bolt_lvl5","gameTexts":true,"name":{"en":"Frost Lance","de":"Frostlanze"}}`.
- **Languages.** The client tries the current language, its primary language, English and finally `*`. If none
  match, the original game translation remains. Omit a slot to keep the original name or description.
  `RegistryTexts.DisplayName` labels the supplied edit even when no game language table is loaded.
- **Conflicts.** The last writer for a slot and language wins: an object changes only the languages it names, while a
  plain string (`*`, every language) replaces what earlier mods gave in any language. The registry report lists contributors under
  `gameTexts`. Unloading the code owner withdraws its slot and language contributions on the next client
  step. Restart to change GameStart declarations, including file-based edits. The startup report and shared
  fingerprint describe the original declarations.
- **World changes.** The client applies the plan on its own step. When the world stops, Kiln restores only
  tags it still owns. If it cannot safely restore a tag, that tag falls back to the original game text.
  Editing an entry that still carries such a tag requires a restart.
- **Kiln's item names.** `Items.DisplayName`, `Items.DisplayNameIn`, `Items.Description` and `Items.DescriptionIn`
  consult the applied per-item texts first. On a dedicated server they read the accepted local plan. A changed
  name has source `Mod`. When a translation is missing, the normal naming rules apply. `Items.TextTags` and
  lookups by the original shared tag still describe the shipped data. Clones keep the original tag.
- **Perks and buffs.** A stock perk or buff's `GameDataEntry.DisplayName`, its registry name and buff names
  in other APIs use the replacement for the requested language when available. The source is `Mod`.
  A perk and a buff can have the same number and still have independent translations.
- **Multiplayer.** Declare shared edits on both peers. When the same shared mods participate in registry boot
  comparison, their values are compared. A refused shared edit skips this comparison and the mod lists decide
  the join. A server-only mod can instead declare `"side": "server"` and `"clients": "kiln"`. Content sync
  carries that mod's translations to compatible clients when sending and accepting content are enabled. A
  client's installed edits win for the same slot and language. Leaving clears all translations received from
  the server. An older client or a vanilla player keeps its own texts.
- **Limits.** A received state can include 2,048 slots of items, perks and buffs and 4,096 slots of
  [lore notes](registries/lore.md), within the usual content limit (`maxContentKiB`, 8 MiB unless the server raises it).
  Lore texts that alone would take a server's state over it are not sent; the rest is. Kiln refuses an invalid snapshot as a
  unit; a lore note the client's game does not have costs that note's text alone. Repeated joins reuse stable text views. The client keeps up to 65,536
  distinct tag translations and 64 MiB of language keys and text over its lifetime (before 0.2.0-dev.33.30: 8,192 and
  8 MiB). A further edit that needs a new view waits for a restart.
- **Availability.** Check `registry.items.game_texts`, `registry.perks.game_texts` or `registry.buffs.game_texts`
  for client presentation. Kiln needs a verified build, matching record layouts, working text hooks and the
  client world lifecycle. It checks the name and description
  separately. If you request both and either fails, Kiln keeps the original texts. A single English or wildcard value works
  when the game language selector is unavailable. The registry report names edits refused at startup.
  For a later refusal, such as a number now belonging to a different object, see the client log.

**Lore notes** (journal pages and the notes that are only objects in the world, since 0.2.0-dev.33.30) take a title and a
text the same way, at GameStart or while the game runs, with no record layout to verify: see [lore](registries/lore.md).

## Fields no game code reads: `not-applicable`

`CapabilityReason.NotApplicable` (12, `"not-applicable"`) marks a registry field that Kiln's per-build evidence shows no game
code reads on the running game build. Setting it would change nothing, so an edit stays refused, as before. The difference
is the reason: `SymbolMissing` or `Policy` means "Kiln cannot reach it here"; `NotApplicable` means "the game ignores it
here". Kiln gives it only from a structured record of the exact game executable (`regmap/notread.json`), never from a guess.
A registry is `NotApplicable` only when every field of it on that side is.

The two sides answer for themselves. On game build 1326332 the server gives `NotApplicable` for `perks.damage.healing`; the client gives
`SymbolMissing`, because its tooltip shows that value. The text of a refused field's row names the field, gives the reason, and says
when an edit would apply if it were not refused:

```text
movement.slope.steepFloor: the game reads this angle: with slope.sliding it sets how much the ground slows a moving character. No lab
round trip has shown an edit taking effect yet; edits stay refused; applies: restart
```

`reason.DisplayName()` gives a player-facing name of any reason ("Not applicable"). Readers built before 0.2.0-dev.33.3 show code 12 as
"unavailable for another reason" with the row's text.
