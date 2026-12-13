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

## Rows added in 0.2.0-dev.31.30 / mod API 0.2.28 (action speed)

| Row | Kind | Reported by | Unconfirmed | What it says |
|---|---|---|---|---|
| `kiln.combat` | service | core | | kiln.combat's table is here |
| `combat.action_speed` | sigdb feature | core (sigdb); Kiln.Combat lowers it | not yet observed in a running game | `ActionSpeed` scales the sequence clock of a player's classified action |
| `combat.heal` | managed | Kiln.Combat | | `Health.Heal` works |
