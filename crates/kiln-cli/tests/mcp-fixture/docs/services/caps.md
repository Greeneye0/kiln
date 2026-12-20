# kiln.caps / Capabilities: what works here, and why not

## States and reasons
| Reason | When |
|---|---|
| `none` | only with `available` |
| `symbol-missing` | a symbol of the feature did not resolve on this game build |
| `service-missing` | the service is not here |
| `wrong-side` | server only on a client, or client only on a server |
| `session` | waits for the session |
| `conflict` | another module changed code the feature needs |
| `not-applicable` | This build never reads the field. An edit would have no effect, so the row stays unavailable (code 12). |
| `reserved` | This version of Kiln does not build the feature, so the row stays unavailable; the launcher lists it under "Not in this version" (code 13). |

## Rows added in 0.2.0-dev.31.30 / mod API 0.2.28 (action speed)

| Row | Kind | Reported by | Unconfirmed | What it says |
|---|---|---|---|---|
| `kiln.combat` | service | core | | kiln.combat's table is here |
| `combat.action_speed` | sigdb feature | core (sigdb); Kiln.Combat lowers it | not yet observed in a running game | `ActionSpeed` scales the sequence clock of a player's classified action |
| `combat.heal` | managed | Kiln.Combat | | `Health.Heal` works |

## Rows added in 0.2.0-dev.33.3

| Row | Kind | Reported by | Unconfirmed | What it says |
|---|---|---|---|---|
| `registry.items.game_texts` | native, static | kiln.content | real client UI and joins | A Kiln client can give one stock item a localized name or description at GameStart. Each requested slot needs a verified mapping. A dedicated server reports `wrong-side`. |
| `registry.perks.game_texts`, `registry.buffs.game_texts` | native, static | kiln.content | stock edits unavailable | Stock perk and buff text edits report `service-older`. Registry additions still accept their own texts. |
