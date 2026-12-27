# players.slot-reuse

Server lab verifying that when a player leaves and another player takes their freed player slot, nothing from the first player leaks to the replacement, while account-owned state stays with the first player when they rejoin in a different slot:

1. **Ada** joins and receives: a Gate invulnerability pin (`Gate.Hold(CreatureState.Invulnerable, GateKey.Of(bot), GateHoldKind.Pin, true)`), `Rules.Apply(bot, PlayerRules.Creative)`, a 10-minute ability cooldown, a `Ui.ShieldBars` shield source, and one journaled `Build.WriteAsync` block edit. Taking 10 damage leaves Ada's health unchanged.
2. **Ada** leaves; **Ben** joins and takes Ada's player slot (and entity id) with a distinct account id.
3. **Ben** takes 10 damage and loses 10 health (no Gate invulnerability or Creative rules left over), has no ability cooldown, has no shield source, and has no Build undo history of Ada's.
4. **Ada** rejoins into a different slot while Ben is still connected: Ada's ability cooldown and Build undo history follow her account (facts requiring `dev33/from1po-c-3338`, commits `581af7519b3` and `97ff107f9b8`, are marked in `scenario.toml`).

Not tested here: anything requiring a real game client (a queued waypoint drawn on a player's screen, client-side visual/HUD effects) cannot be observed with headless bots.
