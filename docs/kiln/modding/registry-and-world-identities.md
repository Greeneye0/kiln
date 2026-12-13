# Localized item texts and unread registry fields

Since 0.2.0-dev.33 you can give one game item its own name and description and identify fields that a particular
game build ignores. See the [service design and evidence](../services/registry-and-world-identities.md).

## One game entry's own name and description

The game names many items with one shared text. Before dev.33 a registry texts edit of a game entry was refused for that
reason: changing the shared text would rename every item that uses it. Now you can name one entry by its exact id:

```text
stage.Items.SetTexts(RegistryId.Game("ammo_t1_spell_ice_bolt_lvl5"), new RegistryTexts { Name = "Frost Lance" });
```

- **One entry, exact id.** The `RegistryId` overload never takes a pattern. The string overload
  (`SetTexts("game:ammo_*", ...)`) is unchanged: it still refuses game entries.
- **Others keep their text.** Kiln gives that item's record a text of its own. Other items that share the game's text are
  not touched.
- **Languages** follow Kiln's rule for every text: the game's language, its primary language, then `en`, then `*`. A text
  with neither `en` nor `*` (a German name alone) shows the game's own text in the languages it lacks. A slot you leave null
  (no `Description`) keeps the game's own.
- **Two mods**: for the same slot and language the later mod in load order shows. `registry.json` lists the entry under
  `gameTexts` with who shows each language, and the conflict names both mods.
- **When**: GameStart (alter or final pass). A later entry point's edit is RestartRequired, as for every texts edit.
- **Where**: each Kiln game client shows the texts, on its own world and on a world it hosts. A dedicated server keeps the
  game's texts (it shows none). Players without Kiln see the game's text.
- **Capabilities**: `registry.items.game_texts` (available on a Kiln client whose text hook is in).
  `registry.perks.game_texts` and `registry.buffs.game_texts` are unavailable (service-older): the perk and buff overloads
  exist so the IR is ready, but this Kiln refuses them by name in `registry.json`.
- **Data packs** write the same edit: `{"registry": "items", "select": "game:ammo_t1_spell_ice_bolt_lvl5", "gameTexts": true,
  "name": {"en": "Frost Lance", "de": "Frostlanze"}}`. `gameTexts` needs an exact id and a `name` or `description`.

## Fields no game code reads: `not-applicable`

`CapabilityReason.NotApplicable` (12, `"not-applicable"`) marks a registry field that Kiln's per-build evidence shows no game
code reads on the running game build. Setting it would change nothing, so an edit stays refused, as before. The difference
is the reason: `SymbolMissing` or `Policy` means "Kiln cannot reach it here"; `NotApplicable` means "the game ignores it
here". Kiln gives it only from a structured record of the exact game executable (`regmap/notread.json`), never from a guess.
A registry is `NotApplicable` only when every field of it on that side is.

`reason.DisplayName()` gives a player-facing name of any reason ("Not applicable"). Readers built before dev.33 show code 12 as
"unavailable for another reason" with the row's text.
