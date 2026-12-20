# localTexts (instance registry)

Generated from schema/registry/localTexts.json by tools/registrygen/registrygen.py: edit the schema, never this page.

The game's own texts on a game client, per language and with the game's markup: a read-only view of its text tables. It belongs to the game client's own Gate and answers in the main menu and on a joined client too. A dedicated server's data has no texts: every read, write and hold there is refused. The key is a language and a page: localTexts[de-de].count, localTexts[de-de:3].texts (without a page: page 0). At most 256 language names from keys are kept while the game runs (a further one is gate:no_key). A read runs on the calling thread, and the first count, pages or texts of a language parses its whole table there (the two languages read last stay parsed). Content.TextIn, Content.TryGetTexts and Content.LoadTextsAsync read the tables on a worker and keep them: most mods use those.

- Key: `language` (one value per language); side: client; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `LocalTexts.<Field>`; refs: `localTexts[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `languages` | list of text | - | - | session | read-only; unproven: reads not blocked, writes and holds refused (no game client runs in a lab: shown by host tests only); The languages the game ships ("en-us", "de-de", ...), in the game's order; the same under every key. One without a known name is left out. |
| `shipped` | bool | - | - | session | read-only; unproven: reads not blocked, writes and holds refused (no game client runs in a lab: shown by host tests only); The game ships the key's language, also while its texts cannot be read yet. False: count, pages and texts are not found. |
| `count` | int 0..2000000 | - | - | session | read-only; unproven: reads not blocked, writes and holds refused (no game client runs in a lab: shown by host tests only); The rows of all the language's pages together; a repeated tag counts once per row. Left out: tag 0, a text longer than 64 KiB (its trailing NUL bytes included) and a text whose row is longer than 65,533 bytes of JSON. |
| `pages` | int 1..2000000 | - | - | session | read-only; unproven: reads not blocked, writes and holds refused (no game client runs in a lab: shown by host tests only); The pages of the language's table: texts reads page 0 .. pages - 1. An empty table has one empty page. |
| `texts` | list of entries | - | - | session | read-only; unproven: reads not blocked, writes and holds refused (no game client runs in a lab: shown by host tests only); The key's page of the table: whole rows in the table's order, at most 60 KiB of JSON. A longer row is a page of its own (at most 65,535 bytes). A page past the last is not found. A tag can have more than one row: Kiln's text readers take the last. |
