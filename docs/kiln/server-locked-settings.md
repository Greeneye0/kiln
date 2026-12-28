# Locked settings: one set of mod settings for everyone on your server

Since 0.2.0-dev.32.37. A server owner picks which mod settings joined players get from the server: all of them, then
exceptions, or only some. While a player is connected, a locked setting has the server's value in their game and they
cannot change it there. When they leave, their own value is back. It is the server owner's choice: it works for every
setting of every Kiln mod config, also settings the mod's author meant for each player (a mod's client config, such as
Kiln Auto Loot's personal settings).

Why it exists: players joining with Kiln Auto Loot had their own looting settings, not the
server's.

## Doing it
- **Launcher**: Servers > your server > Configs > **Locked for players**. Switch on **Lock all mod settings**, then switch
  off the mods, files or single settings players may keep choosing. Every switch saves at once; a running server sends the
  change to everyone connected within a second or two.
- **Kilnwarden**: Configs > **Locked for players**, the same page (owners only may change it).
- **By hand**: `kiln/config/locked-settings.json` on the server (Kiln writes it with comments at the first start; it
  reloads while the server runs):

```jsonc
{
  "lockAll": true,
  "lock": [],
  "unlock": ["mod:busy-hands", "kiln-auto-loot-client:radius"]
}
```

Each item of `lock` and `unlock` is one of:

| Item | Means |
|---|---|
| `mod:<mod id>` | every config of that mod |
| `<config id>` | one config file, its name without `.json` (`kiln-auto-loot-client`) |
| `<config id>:<setting>` | one setting (`kiln-auto-loot-client:radius`), or a section and everything in it (`my-mod:pvp`) |

The most specific item wins: a setting's item over its section's, a section's over its file's, a file's over its mod's,
any item over `lockAll`. An item in both lists is unlocked. With no item and `lockAll` off, a setting is locked only when
its author marked it `[Synced]` (that is what Kiln always did); `unlock` can take a `[Synced]` setting off too.

`lockAll` and `mod:` items cover mods. Kiln's own settings files (`menus`, `game-look`, `backdrop`: how each player's own
screen looks; `rules`, `knowledge`) are locked only by an item that names the file or the setting, so "lock all" never
changes a player's menus or window looks, and a server that wants one of them the same for everyone still can. `sync.json`
and `locked-settings.json` are never locked: `sync.json` holds the player's own protection (`acceptConfigs`, below), and
the lock file is the server's.

## What players see
- In Kiln's Settings and in the mod's Config page, a locked setting is shown with the server's value, disabled, with
  **Set by the server**. A mod with its own settings window should do the same (`ConfigFile.IsFromServer`); one that
  does not yet refuses the change with "is the server's value while you are connected".
- Their own values are never overwritten: the server's values are kept in memory only. Leaving, a lost connection and a
  game that crashes while connected all give the player's own values back (after a crash, at the next start).
- A player can turn the server's values off in their own `kiln/config/sync.json` (`acceptConfigs: false`), which also
  turns off `[Synced]` settings. Locking is not anti-cheat: a server that must enforce a limit checks it on the server
  (Kiln Auto Loot's `limits` do).
- Players without Kiln, or with Kiln older than 0.2.0-dev.32.37, are not affected (older Kiln still gets `[Synced]`
  settings, as before).

## Where the server's values come from
- A config the mod loads on the server (server and shared configs, and every config of a co-op host's own game): its
  current values, the ones on the server's Configs page.
- A config only players' games load. A dedicated server never runs a mod's client part, so a client config (Kiln Auto
  Loot's `kiln-auto-loot-client`) exists there only as files:
  - `kiln/config/.schema/<config id>.json`, the description Kiln writes next to every config, and
  - `kiln/config/<config id>.json`, the values (when it is missing, the mod's defaults go out).

  The launcher's **Use my settings** puts both there, copied from your own game's profile, for any client config of a
  mod on the server; edit the values afterwards on the server's Configs page like any other file. On a rented server,
  copy the two files from your own `kiln/config` (or your profile's config folder) into the server's `kiln/config`.
  Without the `.schema` file the server cannot send the config, and the page says so.
- A mod the server does not have: nothing is sent, players keep their own (a `.schema` file left behind by a mod you
  removed is not used). A setting a player's (older or newer) copy of
  the mod does not have is skipped; a value their copy refuses (another type, out of its range) keeps their own value
  and is logged on both sides.

## Limits
- Values go out in Kiln's `kiln:config` channel, in parts under its message limit (`maxMessageBytes` in
  `kiln/config/network.json`, 256 KiB by default). A single config file larger than that is not sent; the server's
  `kiln.log` says which (`locked settings ...: not sent, over kiln:config's message limit`) and the Locked for players page
  shows it. Raise `maxMessageBytes` on the server and the players if that happens.
- One lock state is at most 64 parts and 16 Mi characters of values in all; configs past that are left out and named the
  same way. A player's game refuses a state over those limits (and keeps what it had), so a broken or hostile server
  cannot fill a player's memory.
- A setting marked `[RequiresRestart]` takes the server's value at the mod's next load while connected (as `[Synced]`
  ones do).
- EMF mods' own settings (`emf/*.ini`) are not covered yet.

## Hints from mod authors
A mod's author can mark settings that are each player's own choice (`[Personal("only changes what you see")]`,
[config.md](config.md#hints-for-server-admins-personal)). The Locked for players page shows the hint, and a client config
is shown as "Each player's own". They are hints: a lock still applies to them.

## For tools
Kiln.Admin's op `config_locks` returns the rules, every config the server can lock with its settings, hints and
decisions, and what is being sent; changes go through `config_set` on the config `locked-settings`
([launcher/admin-protocol.md](launcher/admin-protocol.md)). The protocol: [sync.md](sync.md#config-sync).
